using System.IO;
using System.Text.Json;
using Bilbo.Models;

namespace Bilbo.Services;

public static class SettingsStore
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bilbo");

    /// <summary>Settable for tests only.</summary>
    public static string FilePath { get; internal set; } = Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        MigrateFromFrodo();
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new();
        }
        catch
        {
            // Corrupt or unreadable: start with defaults, but keep a copy, since the next save overwrites the file.
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch { /* nothing more to do */ }
        }
        return new();
    }

    /// <summary>The app used to be called Frodo: carry its settings over once, if Bilbo has none yet.</summary>
    static void MigrateFromFrodo()
    {
        try
        {
            var old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Frodo", "settings.json");
            if (File.Exists(FilePath) || !File.Exists(old)) return;
            Directory.CreateDirectory(Folder);
            File.Copy(old, FilePath);
        }
        catch { /* fall back to defaults */ }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = $"{FilePath}.{Environment.ProcessId}.tmp"; // per process: two windows may save at once
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* never block closing the app over settings */ }
    }

    /// <summary>
    /// For a later window (not the first): saves only its own window and tabs into the settings on disk, so it
    /// doesn't overwrite favorites, Git buttons and other choices another window saved since this one started.
    /// </summary>
    public static void SaveWindowState(AppSettings window)
    {
        var disk = Load();
        disk.Left = window.Left;
        disk.Top = window.Top;
        disk.Width = window.Width;
        disk.Height = window.Height;
        disk.Maximized = window.Maximized;
        disk.SplitRatio = window.SplitRatio;
        disk.LeftPanel = window.LeftPanel;
        disk.RightPanel = window.RightPanel;
        disk.ActivePanel = window.ActivePanel;
        disk.Theme = window.Theme;
        Save(disk);
    }
}
