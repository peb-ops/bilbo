using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bilbo.Services;

namespace Bilbo.Dialogs;

/// <summary>F3 quick viewer: text (with encoding detection), hex for binaries, and images.</summary>
public sealed class ViewerWindow : Window
{
    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".jxr", ".wdp", ".webp", ".heic", ".avif" };

    const int MaxTextBytes = 4 * 1024 * 1024;
    const int MaxHexBytes = 256 * 1024;

    readonly string path;
    readonly ContentControl host = new();
    readonly StackPanel bar = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 8, 10, 8) };
    readonly TextBlock status = new() { Margin = new Thickness(10, 4, 10, 8), Opacity = 0.8 };
    readonly RadioButton textMode = new() { Content = "Text", GroupName = "mode" };
    readonly RadioButton hexMode = new() { Content = "Hex", GroupName = "mode", Margin = new Thickness(16, 0, 0, 0) };
    readonly CheckBox wrap = new() { Content = "Wrap lines", Margin = new Thickness(24, 0, 0, 0) };
    byte[] data = [];
    long fileLength;

    public ViewerWindow(string path)
    {
        this.path = path;
        Title = $"{Path.GetFileName(path)} — Bilbo Viewer";
        Width = 1000;
        Height = 720;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        bar.Children.Add(textMode);
        bar.Children.Add(hexMode);
        bar.Children.Add(wrap);
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(status);
        root.Children.Add(host);
        Content = root;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.F3) { Close(); e.Handled = true; }
        };

        Load();

        textMode.Checked += (_, _) => ShowText();
        hexMode.Checked += (_, _) => ShowHex();
        wrap.Checked += (_, _) => { if (textMode.IsChecked == true) ShowText(); };
        wrap.Unchecked += (_, _) => { if (textMode.IsChecked == true) ShowText(); };
    }

    void Load()
    {
        try
        {
            var info = new FileInfo(path);
            fileLength = info.Length;
            if (ImageExtensions.Contains(info.Extension) && TryShowImage()) return;

            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                data = new byte[(int)Math.Min(fs.Length, MaxTextBytes)];
                fs.ReadExactly(data);
            }

            if (IsBinary(data)) { hexMode.IsChecked = true; ShowHex(); }
            else { textMode.IsChecked = true; ShowText(); }
        }
        catch (Exception ex)
        {
            bar.Visibility = Visibility.Collapsed;
            host.Content = new TextBlock { Text = ex.Message, Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap };
        }
    }

    static bool IsBinary(byte[] d)
    {
        if (d.Length >= 2 && ((d[0] == 0xFF && d[1] == 0xFE) || (d[0] == 0xFE && d[1] == 0xFF))) return false; // UTF-16 BOM
        int n = Math.Min(d.Length, 8000);
        for (int i = 0; i < n; i++) if (d[i] == 0) return true;
        return false;
    }

    bool TryShowImage()
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();

            var image = new Image { Source = bmp, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(8) };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            host.Content = image;
            bar.Visibility = Visibility.Collapsed;
            status.Text = $"{bmp.PixelWidth} × {bmp.PixelHeight} px   ·   {Format.Size(fileLength)}";
            return true;
        }
        catch { return false; }
    }

    void ShowText()
    {
        string text;
        Encoding encoding;
        using (var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
        {
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        // Not valid UTF-8 and no BOM: most likely a legacy single-byte file.
        if (text.Contains('�') && encoding is UTF8Encoding)
        {
            encoding = Encoding.Latin1;
            text = encoding.GetString(data);
        }

        host.Content = MakeTextBox(text, wrap.IsChecked == true);
        status.Text = $"{Format.Size(fileLength)}   ·   {encoding.WebName}" + TruncationNote(data.Length);
    }

    void ShowHex()
    {
        int n = Math.Min(data.Length, MaxHexBytes);
        var sb = new StringBuilder(n / 16 * 80);
        for (int offset = 0; offset < n; offset += 16)
        {
            sb.Append(offset.ToString("X8")).Append("  ");
            for (int i = 0; i < 16; i++)
            {
                sb.Append(offset + i < n ? data[offset + i].ToString("X2") + " " : "   ");
                if (i == 7) sb.Append(' ');
            }
            sb.Append(' ');
            for (int i = 0; i < 16 && offset + i < n; i++)
            {
                byte b = data[offset + i];
                sb.Append(b is >= 32 and < 127 ? (char)b : '.');
            }
            sb.Append('\n');
        }
        host.Content = MakeTextBox(sb.ToString(), false);
        status.Text = $"{Format.Size(fileLength)}   ·   hex" + TruncationNote(n);
    }

    string TruncationNote(int shown) => fileLength > shown ? $"   ·   showing first {Format.Size(shown)}" : "";

    static TextBox MakeTextBox(string text, bool wrap) => new()
    {
        Text = text,
        IsReadOnly = true,
        AcceptsReturn = true,
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
        FontSize = 13,
        TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        BorderThickness = new Thickness(0),
        Margin = new Thickness(8, 0, 8, 0),
    };
}
