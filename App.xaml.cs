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
        // Elevated search helper: no window, no settings; exits when Bilbo closes the pipe.
        if (e.Args.Length == 3 && e.Args[0] == "--indexer")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string pipe = e.Args[1];
            int.TryParse(e.Args[2], out int bilbo);
            new Thread(() =>
            {
                int code = 1;
                try { code = IndexerHost.Run(pipe, bilbo); } catch { /* nothing to report to; just exit */ }
                Dispatcher.BeginInvoke(() => Shutdown(code));
            }) { IsBackground = true, Name = "IndexerHost" }.Start();
            return;
        }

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
        new MainWindow().Show();
    }
}
