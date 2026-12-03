using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Bilbo.Controls;
using Bilbo.Services;

namespace Bilbo.Tests;

public class GitPaneSmokeTests
{
    /// <summary>XAML errors only show when the pane is built: build it with the app's resources and load each view on a small repository.</summary>
    [Fact]
    public void Every_view_loads_on_a_real_repository()
    {
        if (Git.Find() is not { } git) return;
        using var temp = new TempDir(); // its own repository: the tests may run from a copy that isn't a git checkout
        var repo = temp.Path;
        temp.File("a.txt", "one");
        foreach (var args in new[] { "init -q -b main", "add a.txt", "-c user.name=t -c user.email=t@t commit -q -m first" })
            Assert.Equal(0, Git.RunAsync(git, repo, args, _ => { }, CancellationToken.None).Result);
        temp.File("a.txt", "two"); // a change, so Status and Changes have a file to show
        Exception? error = null;
        var shownView = Visibility.Collapsed;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); // as in the app: awaits come back here
                // Not new App(): its startup opens a real main window with this test host's arguments.
                new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }.Resources = AppResources();
                ThemeService.Apply("Dark");
                var pane = new GitPane { Folder = () => repo };
                var window = new Window { Content = pane, Width = 1000, Height = 700, ShowActivated = false, WindowStyle = WindowStyle.None, Left = -3000 };
                window.Show();
                pane.ShowFolder(repo, opening: true);
                var buttons = (System.Collections.IDictionary)typeof(GitPane)
                    .GetField("buttons", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(pane)!;
                foreach (var label in new[] { "History", "Changes", "Branches", "Status" })
                {
                    Pump(TimeSpan.FromSeconds(2));
                    foreach (System.Collections.DictionaryEntry e in buttons)
                        if (((Bilbo.Models.GitButton)e.Key).Label == label)
                            ((Button)e.Value!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                Pump(TimeSpan.FromSeconds(2));
                shownView = ((FrameworkElement)pane.FindName("StatusView")).Visibility;
                window.Close();
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(error);
        Assert.Equal(Visibility.Visible, shownView); // not an error message instead
    }

    /// <summary>App.xaml's resources, read from the source file (they need no code).</summary>
    static ResourceDictionary AppResources()
    {
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "App.xaml"))) dir = dir.Parent;
        var xaml = System.IO.File.ReadAllText(System.IO.Path.Combine(dir!.FullName, "App.xaml"));
        var match = System.Text.RegularExpressions.Regex.Match(xaml, @"<Application\.Resources>(.*)</Application\.Resources>", System.Text.RegularExpressions.RegexOptions.Singleline);
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">"
            + match.Groups[1].Value + "</ResourceDictionary>");
    }

    static void Pump(TimeSpan time)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = time };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }
}
