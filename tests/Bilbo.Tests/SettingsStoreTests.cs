using System.IO;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo.Tests;

[Collection("SettingsStore")] // FilePath is static: these tests must not run at the same time
public class SettingsStoreTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "Bilbo.Tests." + Guid.NewGuid().ToString("N"));
    readonly string realPath = SettingsStore.FilePath;

    public SettingsStoreTests()
    {
        Directory.CreateDirectory(dir);
        SettingsStore.FilePath = Path.Combine(dir, "settings.json");
    }

    public void Dispose()
    {
        SettingsStore.FilePath = realPath;
        try { Directory.Delete(dir, recursive: true); } catch { /* leave it for the OS */ }
    }

    [Fact]
    public void A_corrupt_file_is_kept_as_bad_before_defaults_are_used()
    {
        File.WriteAllText(SettingsStore.FilePath, "{ \"Theme\": ");
        var settings = SettingsStore.Load();
        Assert.Equal("System", settings.Theme);
        Assert.Equal("{ \"Theme\": ", File.ReadAllText(SettingsStore.FilePath + ".bad"));
    }

    [Fact]
    public void A_later_window_saves_only_its_window_and_tabs()
    {
        var first = new AppSettings { InstantSearch = true };
        first.GitButtons.Add(new GitButton { Label = "Log", Arguments = "log" });
        SettingsStore.Save(first); // what the first window saved after the later one started

        var later = new AppSettings { Width = 900, Theme = "Dark", ActivePanel = 1 }; // its stale copy: no Git button
        later.LeftPanel.Tabs.Add(@"C:\later");
        SettingsStore.SaveWindowState(later);

        var disk = SettingsStore.Load();
        Assert.True(disk.InstantSearch);
        Assert.Single(disk.GitButtons);
        Assert.Equal((900.0, "Dark", 1), (disk.Width, disk.Theme, disk.ActivePanel));
        Assert.Equal([@"C:\later"], disk.LeftPanel.Tabs);
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }
}
