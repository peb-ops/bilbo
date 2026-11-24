using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Bilbo.Services;

namespace Bilbo.Models;

/// <summary>One row in a file panel (file, folder or the ".." parent entry).</summary>
public sealed class FileItem : INotifyPropertyChanged
{
    long size = -1;
    bool calculating, isCursor, isMarked;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsParent { get; init; }
    public DateTime Modified { get; init; }
    public FileAttributes Attributes { get; init; }
    public ImageSource? Icon { get; init; }

    /// <summary>Friendly type from the shell, e.g. "PDF Document", "File folder".</summary>
    public string TypeName { get; init; } = "";

    /// <summary>Bytes. -1 for folders whose size has not been calculated.</summary>
    public long Size
    {
        get => size;
        set { size = value; OnChanged(); OnChanged(nameof(SizeText)); }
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
    public string Extension => IsDirectory ? "" : Path.GetExtension(Name).TrimStart('.');
    public string Folder => Path.GetDirectoryName(FullPath) ?? "";

    public string SizeText =>
        IsParent ? "" :
        calculating ? "…" :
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
        $"{Name}\n{TypeName}\nModified {Modified:yyyy-MM-dd HH:mm:ss}" + (Size >= 0 ? $"\n{Format.Size(Size)}" : "");

    public bool IsHidden => !IsParent && (Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0;

    public void BeginSizeCalc() { calculating = true; OnChanged(nameof(SizeText)); }
    public void EndSizeCalc(long bytes) { calculating = false; Size = bytes; }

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
        return new FileItem
        {
            Name = fsi.Name,
            FullPath = fsi.FullName,
            IsDirectory = dir,
            Modified = fsi.LastWriteTime,
            Attributes = attrs,
            Size = dir ? -1 : ((FileInfo)fsi).Length,
            Icon = ShellIcons.Get(fsi.FullName, dir, attrs),
            TypeName = ShellIcons.GetTypeName(fsi.FullName, dir),
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
