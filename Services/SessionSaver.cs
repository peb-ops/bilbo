using System.Windows.Threading;

namespace Bilbo.Services;

/// <summary>
/// Decides when the panels' tabs may be saved. Until <see cref="Start"/> (both panels loaded) they are never
/// captured, so closing during startup keeps the tabs saved last time.
/// </summary>
public sealed class SessionSaver
{
    readonly Action capture, save;
    readonly DispatcherTimer timer;
    bool ready, autoSave, closed;

    /// <param name="capture">Copies the panels' state into the settings.</param>
    /// <param name="save">Writes the settings.</param>
    /// <param name="delay">How long after the last change to save.</param>
    public SessionSaver(Action capture, Action save, TimeSpan delay)
    {
        this.capture = capture;
        this.save = save;
        timer = new DispatcherTimer { Interval = delay };
        timer.Tick += (_, _) => Write();
    }

    /// <summary>Both panels are loaded: their state is complete from now on.</summary>
    public void Start(bool autoSave)
    {
        ready = true;
        this.autoSave = autoSave;
    }

    /// <summary>Something worth saving changed: save once things have been quiet for the delay.</summary>
    public void Changed()
    {
        if (!ready || !autoSave || closed) return;
        timer.Stop();
        timer.Start();
    }

    /// <summary>The window is closing: save now, and never again.</summary>
    public void Close()
    {
        if (closed) return;
        closed = true;
        Write();
    }

    void Write()
    {
        timer.Stop();
        if (ready) capture();
        save();
    }

    /// <summary>
    /// Claims <paramref name="name"/> for this process, or returns null if another one holds it. Keep the result
    /// alive for as long as the claim should last.
    /// </summary>
    public static Mutex? TryClaim(string name)
    {
        try
        {
            var mutex = new Mutex(false, name, out bool isNew);
            if (isNew) return mutex;
            mutex.Dispose(); // holding on to it would keep the name taken after the first window closes
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException or WaitHandleCannotBeOpenedException)
        {
            // Held by a process we may not open (e.g. Bilbo run as admin).
        }
        return null;
    }
}
