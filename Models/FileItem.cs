using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>One row in a file panel (file, folder or the ".." parent entry).</summary>
public sealed class FileItem : INotifyPropertyChanged
{
    long size = -1, sizeBeforeCalc = -1;
    double share;
    bool calculating, isCursor, isMarked;
    DateTime modified;
    FileAttributes attributes;

    /// <summary>Position from <see cref="FileComparer.Rank"/>; only meaningful while <see cref="RankedBy"/> is that comparer.</summary>
    internal int SortRank;
    internal FileComparer? RankedBy;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsParent { get; init; }
    public ImageSource? Icon { get; init; }

    public DateTime Modified
    {
        get => modified;
        set { if (modified != value) { modified = value; OnChanged(); OnChanged(nameof(DateText)); OnChanged(nameof(ToolTipText)); } }
    }

    public FileAttributes Attributes
    {
        get => attributes;
        set { if (attributes != value) { attributes = value; OnChanged(); OnChanged(nameof(IsHidden)); } }
    }

    /// <summary>Friendly type from the shell, e.g. "PDF Document", "File folder".</summary>
    public string TypeName { get; init; } = "";

    /// <summary>Where a junction or symbolic link points; null for anything else.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>Bytes. -1 for folders whose size has not been calculated.</summary>
    public long Size
    {
        get => size;
        set { size = value; OnChanged(); OnChanged(nameof(SizeText)); OnChanged(nameof(ShareText)); }
    }

    /// <summary>The keyboard cursor row of its panel.</summary>
    public bool IsCursor
    {
        get => isCursor;
        set { if (isCursor != value) { isCursor = value; OnChanged(); } }
    }

    /// <summary>Selected (marked) for an operation, as opposed to merely being under the cursor.</summary>
    public bool IsMarked
    {
        get => isMarked;
        set { if (isMarked != value) { isMarked = value; OnChanged(); } }
    }

    public string DisplayName => IsParent ? ".." : Name;

    /// <summary>Flat view: the folder below the listed one that holds this file ("" = the listed folder itself).</summary>
    public string RelativeFolder { get; set; } = "";

    /// <summary>Space map: this item's part of the listed total (0..1).</summary>
    public double Share
    {
        get => share;
        set { if (Math.Abs(share - value) > 0.0001) { share = value; OnChanged(); OnChanged(nameof(ShareText)); } }
    }

    public string ShareText =>
        IsParent || size <= 0 ? "" :
        share >= 0.0995 ? (share * 100).ToString("0") + "%" :
        share >= 0.001 ? (share * 100).ToString("0.0") + "%" :
        "<0.1%";
    public string Extension => IsDirectory ? "" : Path.GetExtension(Name).TrimStart('.');
    public string Folder => Path.GetDirectoryName(FullPath) ?? "";

    public string SizeText =>
        IsParent ? "" :
        calculating ? (size > 0 ? Format.Size(size) + "…" : "…") :
        IsDirectory && size < 0 ? "" :
        Format.Size(size);

    public string DateText
    {
        get
        {
            if (IsParent) return "";
            var today = DateTime.Today;
            if (Modified.Date == today) return "Today " + Modified.ToString("HH:mm");
            if (Modified.Date == today.AddDays(-1)) return "Yesterday " + Modified.ToString("HH:mm");
            return Modified.ToString("MMM d, yyyy");
        }
    }

    public string ToolTipText => IsParent ? "Parent folder" :
        $"{Name}\n{TypeName}\nModified {Modified:yyyy-MM-dd HH:mm:ss}" + (Size >= 0 ? $"\n{Format.Size(Size)}" : "")
        + (LinkTarget != null ? $"\nPoints to {LinkTarget}" : "");

    public bool IsHidden => !IsParent && (Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    public bool IsCalculating => calculating;

    public void BeginSizeCalc() { sizeBeforeCalc = size; calculating = true; Size = 0; }
    /// <summary>Running total while a folder size is being calculated.</summary>
    public void ReportSizeProgress(long bytes) { if (calculating) Size = bytes; }
    public void EndSizeCalc(long bytes) { calculating = false; Size = bytes; }
    /// <summary>Stopped (navigated away, Esc): back to the previous value.</summary>
    public void CancelSizeCalc() { if (!calculating) return; calculating = false; Size = sizeBeforeCalc; }

    /// <summary>Takes over what a file-system change can alter (watcher updates), keeping this object so selection survives.</summary>
    public void UpdateFrom(FileItem fresh)
    {
        Modified = fresh.Modified;
        Attributes = fresh.Attributes;
        if (!IsDirectory && !calculating && size != fresh.Size) Size = fresh.Size;
    }

    public static FileItem CreateParent(string parentPath) => new()
    {
        Name = "..",
        FullPath = parentPath,
        IsDirectory = true,
        IsParent = true,
    };

    public static FileItem From(FileSystemInfo fsi)
    {
        bool dir = fsi is DirectoryInfo;
        var attrs = fsi.Attributes;
        string? linkTarget = null;
        if (attrs.HasFlag(FileAttributes.ReparsePoint)) // also set on cloud placeholders, which have no link target
            try { linkTarget = fsi.LinkTarget; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new FileItem
        {
            Name = fsi.Name,
            FullPath = fsi.FullName,
            IsDirectory = dir,
            Modified = fsi.LastWriteTime,
            Attributes = attrs,
            Size = dir ? -1 : ((FileInfo)fsi).Length,
            Icon = ShellIcons.Get(fsi.FullName, dir, attrs),
            TypeName = linkTarget == null ? ShellIcons.GetTypeName(fsi.FullName, dir)
                     : dir ? "Link to folder" : "Link to file",
            LinkTarget = linkTarget,
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
