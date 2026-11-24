using System.IO;
using System.Text.Json;
using Bilbo.Models;

namespace Bilbo.Services;

public static class SettingsStore
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Bilbo");

    public static string FilePath { get; } = Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        MigrateFromFrodo();
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new();
        }
        catch { /* corrupt or unreadable: start with defaults */ }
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
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* never block closing the app over settings */ }
    }
}
