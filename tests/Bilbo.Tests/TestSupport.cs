using System.IO;
using System.Windows.Threading;
using Bilbo.Models;

namespace Bilbo.Tests;

/// <summary>A unique folder under %TEMP%, deleted on dispose.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bilbo-tests", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Sub(string name)
    {
        var p = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(p);
        return p;
    }

    public string File(string relative, string content = "x", DateTime? modified = null)
    {
        var p = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content);
        if (modified != null) System.IO.File.SetLastWriteTime(p, modified.Value);
        return p;
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { /* leave it for the OS */ }
    }
}

public static class Items
{
    public static FileItem File(string name, long size = 1, DateTime? modified = null, string folder = @"C:\x") => new()
    {
        Name = name,
        FullPath = Path.Combine(folder, name),
        Size = size,
        Modified = modified ?? new DateTime(2026, 1, 1, 12, 0, 0),
    };

    public static FileItem Dir(string name, string folder = @"C:\x") => new()
    {
        Name = name,
        FullPath = Path.Combine(folder, name),
        IsDirectory = true,
        Modified = new DateTime(2026, 1, 1, 12, 0, 0),
    };
}

/// <summary>Runs async test code on an STA thread with a WPF dispatcher (CollectionViews must be changed on their own thread).</summary>
public static class Ui
{
    public static void Run(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(async () =>
            {
                try { await body(); }
                catch (Exception ex) { failure = ex; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
            dispatcher.InvokeShutdown();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60))) throw new TimeoutException("UI test did not finish");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
