using Bilbo.Services;

namespace Bilbo.Tests;

public class SessionSaverTests
{
    static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(50);
    static Task Wait() => Task.Delay(400);

    [Fact]
    public void Closing_during_startup_saves_without_touching_the_saved_tabs() => Ui.Run(() =>
    {
        int captured = 0, saved = 0;
        var s = new SessionSaver(() => captured++, () => saved++, Delay);
        s.Close();
        Assert.Equal((0, 1), (captured, saved));
        return Task.CompletedTask;
    });

    [Fact]
    public void Closing_after_startup_saves_the_tabs_once_and_ends_saving() => Ui.Run(async () =>
    {
        int captured = 0, saved = 0;
        var s = new SessionSaver(() => captured++, () => saved++, Delay);
        s.Start(autoSave: true);
        s.Changed(); // pending when the window closes
        s.Close();
        s.Close();
        s.Changed();
        await Wait();
        Assert.Equal((1, 1), (captured, saved));
    });

    [Fact]
    public void Several_changes_are_saved_once() => Ui.Run(async () =>
    {
        int captured = 0, saved = 0;
        var s = new SessionSaver(() => captured++, () => saved++, Delay);
        s.Start(autoSave: true);
        s.Changed();
        s.Changed();
        s.Changed();
        Assert.Equal(0, saved);
        await Wait();
        Assert.Equal((1, 1), (captured, saved));
    });

    [Fact]
    public void Nothing_is_saved_before_startup_finishes_or_in_later_windows() => Ui.Run(async () =>
    {
        int saved = 0;
        var s = new SessionSaver(() => { }, () => saved++, Delay);
        s.Changed(); // panels still loading
        await Wait();
        s.Start(autoSave: false); // not the first window
        s.Changed();
        await Wait();
        Assert.Equal(0, saved);
        s.Close(); // still saves on close
        Assert.Equal(1, saved);
    });

    [Fact]
    public void Only_one_window_holds_the_claim_until_it_closes()
    {
        var name = @"Local\Bilbo.Tests." + Guid.NewGuid().ToString("N");
        var first = SessionSaver.TryClaim(name);
        Assert.NotNull(first);
        Assert.Null(SessionSaver.TryClaim(name));
        first.Dispose();
        using var next = SessionSaver.TryClaim(name);
        Assert.NotNull(next);
    }
}
