using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Controls;

/// <summary>Quick view of the item under the active panel's cursor (Ctrl+Q). Replaces the inactive panel.</summary>
public partial class PreviewPane : UserControl
{
    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".jxr", ".wdp", ".webp", ".heic", ".avif" };

    const int TextBytes = 64 * 1024;
    const long MaxImageBytes = 200L * 1024 * 1024;
    const int MaxImageWidth = 1600;

    int version;
    string? shownPath;

    public event Action? CloseRequested;

    public PreviewPane() => InitializeComponent();

    void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    public async void Show(FileItem? item)
    {
        if (item?.FullPath == shownPath && item != null) return;
        int v = ++version;
        shownPath = item?.FullPath;
        Details.Children.Clear();
        Details.RowDefinitions.Clear();

        if (item == null || item.IsParent)
        {
            BigIcon.Source = null;
            NameText.Text = item?.IsParent == true ? "Parent folder" : "Nothing selected";
            TypeText.Text = "";
            Body.Content = Message("Move the cursor to a file or folder to preview it.");
            return;
        }

        BigIcon.Source = ShellIcons.GetLarge(item.FullPath, item.IsDirectory, item.Attributes);
        NameText.Text = item.Name;
        TypeText.Text = item.TypeName;

        AddDetail("Location", item.Folder);
        if (item.LinkTarget != null) AddDetail("Points to", item.LinkTarget);
        AddDetail("Modified", item.Modified.ToString("f"));
        try { AddDetail("Created", (item.IsDirectory ? Directory.GetCreationTime(item.FullPath) : File.GetCreationTime(item.FullPath)).ToString("f")); }
        catch { /* not readable */ }
        if (!item.IsDirectory) AddDetail("Size", $"{Format.Size(item.Size)}  ({item.Size:N0} bytes)");
        var attrs = DescribeAttributes(item.Attributes);
        if (attrs.Length > 0) AddDetail("Attributes", attrs);

        Body.Content = Message("Loading…");
        try
        {
            object content;
            if (item.IsDirectory)
            {
                var (dirs, files, more) = await Task.Run(() => CountChildren(item.FullPath));
                if (v != version) return;
                content = Message($"{dirs:N0} folders · {files:N0} files{(more ? "+" : "")}\n\nPress Space to calculate the folder size.");
                if (item.Size >= 0) AddDetail("Size", Format.Size(item.Size));
            }
            else if (ImageExtensions.Contains(Path.GetExtension(item.Name)) && item.Size <= MaxImageBytes)
            {
                var (image, width, height) = await Task.Run(() => LoadImage(item.FullPath));
                if (v != version) return;
                AddDetail("Dimensions", $"{width} × {height} px");
                var img = new Image { Source = image, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(8) };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                content = img;
            }
            else
            {
                var text = await Task.Run(() => ReadText(item.FullPath));
                content = text == null
                    ? Message("No preview for this file type.\n\nF3 opens the viewer, Enter opens it with its app.")
                    : TextView(text + (item.Size > TextBytes ? "\n\n… (first 64 KB)" : ""));
            }
            if (v == version) Body.Content = content;
        }
        catch (Exception ex)
        {
            if (v == version) Body.Content = Message("Can't preview this item:\n" + ex.Message);
        }
    }

    /// <summary>Forget the shown item so the next Show reloads it (e.g. after a refresh).</summary>
    public void Invalidate() => shownPath = null;

    void AddDetail(string label, string value)
    {
        int row = Details.RowDefinitions.Count;
        Details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var l = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 3, 16, 3) };
        l.SetResourceReference(TextBlock.ForegroundProperty, "BilboMuted");
        var v = new TextBlock { Text = value, FontSize = 13, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(l, row);
        Grid.SetRow(v, row);
        Grid.SetColumn(v, 1);
        Details.Children.Add(l);
        Details.Children.Add(v);
    }

    static FrameworkElement Message(string text)
    {
        var t = new TextBlock
        {
            Text = text,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "BilboMuted");
        return t;
    }

    static FrameworkElement TextView(string text)
    {
        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Padding = new Thickness(10, 8, 10, 8),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        box.SetResourceReference(TextBox.ForegroundProperty, "BilboText");
        return box;
    }

    static (int Dirs, int Files, bool More) CountChildren(string path)
    {
        int dirs = 0, files = 0;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var fsi in new DirectoryInfo(path).EnumerateFileSystemInfos("*", options))
        {
            if (fsi is DirectoryInfo) dirs++; else files++;
            if (dirs + files >= 100_000) return (dirs, files, true);
        }
        return (dirs, files, false);
    }

    /// <summary>
    /// The image with its longer side at most <paramref name="maxSide"/> pixels, plus its real size. It is decoded at that size,
    /// so a huge photo never takes its full size in memory. Frozen: safe to load on another thread.
    /// </summary>
    internal static (BitmapSource Image, int Width, int Height) LoadImage(string path, int maxSide = MaxImageWidth)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // DelayCreation: reads only the header, for the real size.
        var header = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        int width = header.PixelWidth, height = header.PixelHeight;
        fs.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // read it all now, so the file can be closed
        image.StreamSource = fs;
        if (width >= height && width > maxSide) image.DecodePixelWidth = maxSide; // one side only: the other keeps the aspect
        else if (height > width && height > maxSide) image.DecodePixelHeight = maxSide;
        image.EndInit();
        image.Freeze();
        return (image, width, height);
    }

    /// <summary>First 64 KB as text, or null for binary content.</summary>
    static string? ReadText(string path)
    {
        byte[] data;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            data = new byte[(int)Math.Min(fs.Length, TextBytes)];
            fs.ReadExactly(data);
        }
        bool utf16 = data.Length >= 2 && ((data[0] == 0xFF && data[1] == 0xFE) || (data[0] == 0xFE && data[1] == 0xFF));
        if (!utf16)
            for (int i = 0; i < Math.Min(data.Length, 8000); i++)
                if (data[i] == 0) return null;

        using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        if (text.Contains('�') && reader.CurrentEncoding is UTF8Encoding) text = Encoding.Latin1.GetString(data);
        return text;
    }

    static string DescribeAttributes(FileAttributes a)
    {
        var parts = new List<string>();
        if (a.HasFlag(FileAttributes.ReadOnly)) parts.Add("Read-only");
        if (a.HasFlag(FileAttributes.Hidden)) parts.Add("Hidden");
        if (a.HasFlag(FileAttributes.System)) parts.Add("System");
        if (a.HasFlag(FileAttributes.Compressed)) parts.Add("Compressed");
        if (a.HasFlag(FileAttributes.Encrypted)) parts.Add("Encrypted");
        if (a.HasFlag(FileAttributes.ReparsePoint)) parts.Add("Link");
        return string.Join(", ", parts);
    }
}
