using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Bilbo.Services;

public enum LinkKind { Junction, SymbolicLink }

/// <summary>
/// Creates and removes links. Local folders get a junction (works without admin rights or Developer Mode);
/// files and network folders get a symbolic link, which Windows only allows with one of those.
/// </summary>
public static class Links
{
    public const string NoRightsMessage =
        "Windows only allows symbolic links with Developer Mode on (Settings → System → For developers) or when Bilbo runs as administrator.";

    public static LinkKind KindFor(string target) =>
        Directory.Exists(target) && !target.StartsWith(@"\\") && Path.IsPathFullyQualified(target)
            ? LinkKind.Junction : LinkKind.SymbolicLink;

    /// <summary>A free name for a link to <paramref name="target"/> in <paramref name="folder"/>: its own name,
    /// or, if that is taken and <paramref name="renameIfTaken"/> is set, "name - Link", "name - Link (2)"…</summary>
    public static string LinkPath(string target, string folder, bool renameIfTaken)
    {
        var name = Path.GetFileName(target.TrimEnd('\\', '/'));
        if (name.Length == 0) name = target.TrimEnd('\\', '/', ':'); // a drive root: "D:\" → "D"
        var path = Path.Combine(folder, name);
        if (!renameIfTaken || !Undo.Exists(path)) return path;
        bool isDir = Directory.Exists(target);
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? "" : Path.GetExtension(name);
        for (int n = 1; ; n++)
        {
            path = Path.Combine(folder, $"{stem} - Link{(n == 1 ? "" : $" ({n})")}{ext}");
            if (!Undo.Exists(path)) return path;
        }
    }

    /// <summary>Creates a link at <paramref name="link"/> (which must not exist) pointing to <paramref name="target"/>.</summary>
    /// <exception cref="IOException">With a readable reason, including missing rights for symbolic links.</exception>
    public static LinkKind Create(string link, string target)
    {
        target = Path.GetFullPath(target);
        if (Undo.Exists(link)) throw new IOException($"\"{link}\" already exists.");
        bool isDir = Directory.Exists(target);
        if (!isDir && !File.Exists(target)) throw new FileNotFoundException($"\"{target}\" doesn't exist.");

        var kind = KindFor(target);
        try
        {
            if (kind == LinkKind.Junction) CreateJunction(link, target);
            else if (isDir) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (kind == LinkKind.SymbolicLink && ex.HResult == ERROR_PRIVILEGE_NOT_HELD)
        {
            throw new IOException(NoRightsMessage, ex);
        }
        return kind;
    }

    /// <summary>True if the item at the path is itself a link (junction or symbolic link), not a regular item.</summary>
    public static bool IsLink(string path)
    {
        try
        {
            FileSystemInfo fsi = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return fsi.Exists && fsi.LinkTarget != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes only the link itself; what it points to is never touched. Refuses anything that isn't a link.</summary>
    public static void Remove(string link)
    {
        if (!IsLink(link)) throw new IOException($"\"{link}\" is not a link, so it was left alone.");
        // Non-recursive: deletes the link entry; it never enters the target folder.
        if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
        else File.Delete(link);
    }

    static void CreateJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        try
        {
            using var handle = CreateFileW(link, GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception();

            // REPARSE_DATA_BUFFER for IO_REPARSE_TAG_MOUNT_POINT: substitute name "\??\C:\x", then print name "C:\x".
            var print = target.Length > 3 ? target.TrimEnd('\\') : target;
            var substitute = Encoding.Unicode.GetBytes(@"\??\" + print);
            var printBytes = Encoding.Unicode.GetBytes(print);
            int pathBytes = substitute.Length + 2 + printBytes.Length + 2;
            var buffer = new byte[8 + 8 + pathBytes];
            using (var w = new BinaryWriter(new MemoryStream(buffer)))
            {
                w.Write(IO_REPARSE_TAG_MOUNT_POINT);
                w.Write((ushort)(8 + pathBytes)); // ReparseDataLength
                w.Write((ushort)0);
                w.Write((ushort)0); w.Write((ushort)substitute.Length);
                w.Write((ushort)(substitute.Length + 2)); w.Write((ushort)printBytes.Length);
                w.Write(substitute); w.Write((ushort)0);
                w.Write(printBytes); w.Write((ushort)0);
            }
            if (!DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception();
        }
        catch (Win32Exception ex)
        {
            try { Directory.Delete(link); } catch { /* left as an empty folder */ }
            throw new IOException($"Couldn't create a junction at \"{link}\": {ex.Message}", ex);
        }
    }

    const int ERROR_PRIVILEGE_NOT_HELD = unchecked((int)0x80070522); // 1314 as an HRESULT
    const uint GENERIC_WRITE = 0x40000000, OPEN_EXISTING = 3, FSCTL_SET_REPARSE_POINT = 0x000900A4,
               IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003,
               FILE_FLAG_BACKUP_SEMANTICS = 0x02000000, FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize,
        IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);
}
