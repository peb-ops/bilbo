using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using Bilbo.Services;

namespace Bilbo.Dialogs;

public sealed record StatRow(string Label, string Value, bool Warn = false);

public sealed record OpRow(string Name, string Count, string Last, string Median, string P95, string Worst, bool Warn, bool Helper);

/// <summary>
/// Live resource use and operation timings of Bilbo and its search helper (Ctrl+Shift+F12). Samples once a second
/// and runs the UI-delay probe only while open.
/// </summary>
public partial class PerfWindow : Window
{
    /// <summary>Operations whose p95 is above this are highlighted.</summary>
    const double SlowMs = 500;

    static readonly DateTime Started = Process.GetCurrentProcess().StartTime;

    readonly Func<InstantSearch?> search;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly UiLagProbe probe;
    ProcessSnapshot lastSelf;
    ProcessSnapshot? lastHelper;
    HelperStats? helper;
    double selfCpu, helperCpu;
    bool refreshing;

    public PerfWindow(Func<InstantSearch?> search)
    {
        InitializeComponent();
        this.search = search;
        probe = new UiLagProbe(Dispatcher);
        lastSelf = ProcessSnapshot.Take();
        timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) => { await RefreshAsync(); timer.Start(); };
        Closed += (_, _) => { timer.Stop(); probe.Dispose(); };
    }

    async Task RefreshAsync()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var now = await Task.Run(ProcessSnapshot.Take);
            selfCpu = ProcessSnapshot.CpuPercent(lastSelf, now);
            lastSelf = now;

            var s = search();
            if (s?.Current == InstantSearch.State.Running)
            {
                var stats = await s.StatsAsync();
                if (stats != null)
                {
                    if (lastHelper is { } before) helperCpu = ProcessSnapshot.CpuPercent(before, stats.Process);
                    lastHelper = stats.Process;
                    helper = stats;
                }
            }
            else
            {
                helper = null;
                lastHelper = null;
            }
            if (IsLoaded) Render(now, s);
        }
        finally { refreshing = false; }
    }

    void Render(ProcessSnapshot self, InstantSearch? s)
    {
        BilboRows.ItemsSource = ProcessRows(self, selfCpu, includeUptime: true);
        UiRows.ItemsSource = UiRowsNow();
        HelperRows.ItemsSource = HelperRowsNow(s);
        var ops = OpRowsNow();
        OpRows.ItemsSource = ops;
        NoOps.Visibility = ops.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static List<StatRow> ProcessRows(ProcessSnapshot p, double cpu, bool includeUptime)
    {
        var rows = new List<StatRow>
        {
            new("CPU", $"{cpu:0.0} % of the machine ({Environment.ProcessorCount} logical cores)"),
            new("Memory", $"{Format.Size(p.WorkingSet)} in RAM · {Format.Size(p.PrivateBytes)} private"),
            new("Managed heap", Format.Size(p.ManagedHeap)),
            new("Garbage collections", $"{p.Gen0:N0} / {p.Gen1:N0} / {p.Gen2:N0} (gen 0 / 1 / 2) · {p.GcPauseMs:N0} ms paused in total"),
            new("Threads", p.Threads.ToString(CultureInfo.CurrentCulture)),
        };
        if (includeUptime) rows.Add(new("Running for", Duration(DateTime.Now - Started)));
        return rows;
    }

    List<StatRow> UiRowsNow()
    {
        double worst = probe.WorstLastMinute;
        return
        [
            new("Input delay now", Ms(probe.Last), probe.Last >= UiLagProbe.HitchMs),
            new("Worst in the last minute", Ms(worst), worst >= UiLagProbe.HitchMs),
            new($"Hitches over {UiLagProbe.HitchMs:0} ms", $"{probe.Hitches:N0} since this window opened", probe.Hitches > 0),
        ];
    }

    List<StatRow> HelperRowsNow(InstantSearch? s)
    {
        if (s == null || s.Current == InstantSearch.State.Off)
            return [new("Status", "Off: instant search isn't on (Ctrl+K → Enable instant search)")];
        if (s.Current != InstantSearch.State.Running || helper == null)
            return [new("Status", s.StatusText, s.Current == InstantSearch.State.Failed)];

        var rows = new List<StatRow> { new("Status", s.StatusText) };
        rows.AddRange(ProcessRows(helper.Process, helperCpu, includeUptime: false));
        foreach (var d in helper.Drives)
            rows.Add(new($"Index {d.Root.TrimEnd('\\')}", $"{d.Items:N0} items · about {Format.Size(d.Bytes)}"));
        rows.Add(new("Index total", $"about {Format.Size(helper.Drives.Sum(d => d.Bytes))}"));
        rows.Add(new("Journal", $"{helper.JournalChanges:N0} changes applied · checked every second"));
        return rows;
    }

    List<OpRow> OpRowsNow()
    {
        var rows = Perf.Summaries().Select(o => Row(o, helperOp: false)).ToList();
        if (helper != null) rows.AddRange(helper.Operations.Select(o => Row(o, helperOp: true)));
        return rows;

        static OpRow Row(OpSummary o, bool helperOp) =>
            new(helperOp ? $"Helper · {o.Name}" : o.Name, o.Count.ToString("N0", CultureInfo.CurrentCulture),
                Num(o.Last), Num(o.Median), Num(o.P95), Num(o.Max), o.P95 >= SlowMs, helperOp);
    }

    static string Num(double ms) => ms < 10 ? ms.ToString("0.0", CultureInfo.CurrentCulture) : ms.ToString("N0", CultureInfo.CurrentCulture);
    static string Ms(double ms) => Num(ms) + " ms";

    static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{t.Minutes} min {t.Seconds} s" : $"{t.Seconds} s";

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        Perf.Reset();
        probe.Reset();
        _ = RefreshAsync();
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Report()); Footer.Text = "Report copied to the clipboard."; }
        catch (Exception ex) { Footer.Text = "Couldn't copy: " + ex.Message; }
    }

    /// <summary>Plain-text snapshot of everything shown, for pasting into an issue.</summary>
    string Report()
    {
        var sb = new StringBuilder();
        var version = typeof(PerfWindow).Assembly.GetName().Version;
        sb.AppendLine($"Bilbo {version} performance report, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"{Environment.OSVersion}, {Environment.ProcessorCount} logical cores, .NET {Environment.Version}");
        Section("Bilbo", ProcessRows(lastSelf, selfCpu, includeUptime: true));
        Section("UI responsiveness", UiRowsNow());
        Section("Search helper", HelperRowsNow(search()));

        sb.AppendLine().AppendLine("Operations (ms)");
        sb.AppendLine($"  {"Operation",-36}{"Count",8}{"Last",9}{"Median",9}{"p95",9}{"Worst",9}");
        foreach (var o in OpRowsNow())
            sb.AppendLine($"  {o.Name,-36}{o.Count,8}{o.Last,9}{o.Median,9}{o.P95,9}{o.Worst,9}");
        return sb.ToString();

        void Section(string title, List<StatRow> rows)
        {
            sb.AppendLine().AppendLine(title);
            foreach (var r in rows) sb.AppendLine($"  {r.Label + ":",-28}{r.Value}");
        }
    }
}
