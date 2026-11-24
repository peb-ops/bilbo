using System.Windows;
using Bilbo.Models;
using Bilbo.Services;

namespace Bilbo;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();

    /// <summary>Optional folder passed on the command line (opens in the active panel).</summary>
    public static string? StartupPath { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        Settings = SettingsStore.Load();
        if (e.Args.Length > 0) StartupPath = e.Args[0];

        ThemeService.Apply(Settings.Theme);
        // Load the folder icon once on the UI (STA) thread; background threads then hit the cache.
        _ = ShellIcons.FolderIcon;

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Bilbo", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        base.OnStartup(e);
    }
}
