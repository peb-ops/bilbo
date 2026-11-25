using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Bilbo.Services;

/// <summary>
/// Reads an NTFS volume's file table (MFT) and change journal (USN). Opening a volume needs admin rights,
/// which is why this runs in the elevated indexer helper only.
/// </summary>
public sealed class NtfsVolume : IDisposable
{
    const uint GENERIC_READ = 0x80000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4;
    const uint OPEN_EXISTING = 3;
    const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    const uint FSCTL_ENUM_USN_DATA = 0x000900B3;
    const uint FSCTL_READ_USN_JOURNAL = 0x000900BB;
    const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4;
    const int ERROR_HANDLE_EOF = 38;
    const int ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178, ERROR_JOURNAL_NOT_ACTIVE = 1179, ERROR_JOURNAL_ENTRY_DELETED = 1181;

    const uint USN_REASON_FILE_CREATE = 0x00000100;
    const uint USN_REASON_FILE_DELETE = 0x00000200;
    const uint USN_REASON_RENAME_OLD_NAME = 0x00001000;
    const uint USN_REASON_RENAME_NEW_NAME = 0x00002000;
    const uint USN_REASON_BASIC_INFO_CHANGE = 0x00008000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? inBuffer, int inSize,
                                       byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out BY_HANDLE_FILE_INFORMATION info);

    readonly SafeFileHandle volume;
    readonly byte[] buffer = new byte[256 * 1024];
    ulong journalId;
    long nextUsn;

    /// <param name="root">Drive root such as "C:\".</param>
    public NtfsVolume(string root)
    {
        Root = root.EndsWith('\\') ? root : root + "\\";
        volume = CreateFileW(@"\\.\" + Root.TrimEnd('\\'), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                             IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (volume.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot open volume {Root}");
        RootFrn = ReadRootFrn(Root);
    }

    public string Root { get; }
    public ulong RootFrn { get; }
    /// <summary>False if the volume has no active change journal: the index then won't follow changes.</summary>
    public bool HasJournal { get; private set; }
    /// <summary>Journal records applied to the index since this volume was opened.</summary>
    public long ChangesApplied { get; private set; }

    /// <summary>Reads every file and folder from the MFT into <paramref name="index"/>; reports the running count.</summary>
    public void ReadAll(FileIndex index, Action<int>? progress = null, CancellationToken token = default)
    {
        HasJournal = QueryJournal(out journalId, out nextUsn);

        var input = new byte[24]; // MFT_ENUM_DATA_V0: StartFileReferenceNumber, LowUsn, HighUsn
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16), long.MaxValue);
        ulong start = 0;
        int count = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteUInt64LittleEndian(input, start);
            if (!DeviceIoControl(volume, FSCTL_ENUM_USN_DATA, input, input.Length, buffer, buffer.Length, out int got, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_HANDLE_EOF) break;
                throw new Win32Exception(err, $"Reading the file table of {Root} failed");
            }
            if (got <= 8) break;
            start = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
            foreach (var r in Records(buffer, got))
            {
                index.Set(r.Frn, r.Parent, r.Name, r.Attributes);
                count++;
            }
            progress?.Invoke(count);
        }
    }

    /// <summary>
    /// Applies journal records written since the last call. Returns false if the journal was reset or wrapped
    /// past our position: the caller should re-read the whole volume.
    /// </summary>
    public bool ApplyChanges(FileIndex index)
    {
        if (!HasJournal) return true;
        var input = new byte[40]; // READ_USN_JOURNAL_DATA_V0
        while (true)
        {
            BinaryPrimitives.WriteInt64LittleEndian(input, nextUsn);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(8),
                USN_REASON_FILE_CREATE | USN_REASON_FILE_DELETE | USN_REASON_RENAME_OLD_NAME | USN_REASON_RENAME_NEW_NAME | USN_REASON_BASIC_INFO_CHANGE);
            // ReturnOnlyOnClose = 0, Timeout = 0, BytesToWaitFor = 0: return at once.
            BinaryPrimitives.WriteUInt64LittleEndian(input.AsSpan(32), journalId);
            if (!DeviceIoControl(volume, FSCTL_READ_USN_JOURNAL, input, input.Length, buffer, buffer.Length, out int got, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err is ERROR_JOURNAL_ENTRY_DELETED or ERROR_JOURNAL_NOT_ACTIVE or ERROR_JOURNAL_DELETE_IN_PROGRESS) return false;
                throw new Win32Exception(err, $"Reading the change journal of {Root} failed");
            }
            if (got < 8) return true;
            long next = BinaryPrimitives.ReadInt64LittleEndian(buffer);
            foreach (var r in Records(buffer, got))
            {
                if ((r.Reason & USN_REASON_FILE_DELETE) != 0) index.Remove(r.Frn);
                else if ((r.Reason & (USN_REASON_FILE_CREATE | USN_REASON_RENAME_NEW_NAME | USN_REASON_BASIC_INFO_CHANGE)) != 0)
                    index.Set(r.Frn, r.Parent, r.Name, r.Attributes);
                // RENAME_OLD_NAME alone: the matching RENAME_NEW_NAME record carries the new name and parent.
                ChangesApplied++;
            }
            if (next == nextUsn) return true;
            nextUsn = next;
        }
    }

    readonly record struct Record(ulong Frn, ulong Parent, string Name, uint Attributes, uint Reason);

    /// <summary>USN_RECORD_V2 / V3 entries after the 8-byte header. V3 (128-bit ids): NTFS ids fit in the low 64 bits.</summary>
    static List<Record> Records(byte[] data, int length)
    {
        var list = new List<Record>();
        int offset = 8;
        while (offset + 60 <= length)
        {
            var span = data.AsSpan(offset);
            int recordLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(span);
            if (recordLength <= 0 || offset + recordLength > length) break;
            int major = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
            ulong frn, parent;
            uint reason, attributes;
            int nameLength, nameOffset;
            if (major == 2)
            {
                frn = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
                parent = BinaryPrimitives.ReadUInt64LittleEndian(span[16..]);
                reason = BinaryPrimitives.ReadUInt32LittleEndian(span[40..]);
                attributes = BinaryPrimitives.ReadUInt32LittleEndian(span[52..]);
                nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[56..]);
                nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[58..]);
            }
            else if (major == 3)
            {
                frn = BinaryPrimitives.ReadUInt64LittleEndian(span[8..]);
                parent = BinaryPrimitives.ReadUInt64LittleEndian(span[24..]);
                reason = BinaryPrimitives.ReadUInt32LittleEndian(span[56..]);
                attributes = BinaryPrimitives.ReadUInt32LittleEndian(span[68..]);
                nameLength = BinaryPrimitives.ReadUInt16LittleEndian(span[72..]);
                nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(span[74..]);
            }
            else
            {
                offset += recordLength;
                continue;
            }
            var name = Encoding.Unicode.GetString(data, offset + nameOffset, nameLength);
            list.Add(new Record(frn, parent, name, attributes, reason));
            offset += recordLength;
        }
        return list;
    }

    bool QueryJournal(out ulong id, out long next)
    {
        id = 0;
        next = 0;
        var output = new byte[80];
        if (!DeviceIoControl(volume, FSCTL_QUERY_USN_JOURNAL, null, 0, output, output.Length, out _, IntPtr.Zero)) return false;
        id = BinaryPrimitives.ReadUInt64LittleEndian(output);
        next = BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(16));
        return true;
    }

    static ulong ReadRootFrn(string root)
    {
        using var dir = CreateFileW(root, 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero,
                                    OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (dir.IsInvalid || !GetFileInformationByHandle(dir, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot read the root folder of {root}");
        return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
    }

    /// <summary>Local fixed NTFS drives that are ready.</summary>
    public static List<string> IndexableRoots() =>
        DriveInfo.GetDrives()
            .Where(d => { try { return d.DriveType == DriveType.Fixed && d.IsReady && d.DriveFormat == "NTFS"; } catch { return false; } })
            .Select(d => d.Name)
            .ToList();

    public void Dispose() => volume.Dispose();
}
