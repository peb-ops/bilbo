using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Windows.Threading;

namespace Bilbo.Services;

/// <summary>Timing statistics of one operation (milliseconds).</summary>
public sealed record OpSummary(string Name, long Count, double Last, double Median, double P95, double Max)
{
    public void Write(BinaryWriter w)
    {
        w.Write(Name); w.Write(Count); w.Write(Last); w.Write(Median); w.Write(P95); w.Write(Max);
    }

    public static OpSummary Read(BinaryReader r) =>
        new(r.ReadString(), r.ReadInt64(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
}

/// <summary>
/// Operation timings. Recording costs a lock and an array write; nothing runs in the background. The same numbers
/// go to the "Bilbo" <see cref="Meter"/>, so they can also be watched live from outside:
/// <c>dotnet-counters monitor -n Bilbo --counters Bilbo,System.Runtime</c>.
/// </summary>
public static class Perf
{
    public const string FolderLoad = "Folder load";
    public const string FlatScan = "Flat-view scan";
    public const string FolderSize = "Folder size";
    public const string SearchRoundTrip = "Instant search (round trip)";
    public const string IndexSearch = "Index search";
    public const string JournalCheck = "Journal check";
    public static string IndexBuild(string root) => $"Index build {root.TrimEnd('\\')}";

    public static readonly Meter Meter = new("Bilbo");
    static readonly Histogram<double> Durations = Meter.CreateHistogram<double>("bilbo.operation.duration", "ms", "Duration of Bilbo operations");
    static readonly ConcurrentDictionary<string, OpStats> Ops = new();

    public static void Record(string operation, double milliseconds)
    {
        Ops.GetOrAdd(operation, _ => new OpStats()).Add(milliseconds);
        if (Durations.Enabled) Durations.Record(milliseconds, new KeyValuePair<string, object?>("operation", operation));
    }

    /// <summary>Milliseconds since a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
    public static double Since(long timestamp) => Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;

    public static List<OpSummary> Summaries() =>
        Ops.Select(kv => kv.Value.Summary(kv.Key)).Where(s => s.Count > 0).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

    public static void Reset() => Ops.Clear();

    /// <summary>Count, last and worst over the whole run; median and p95 over the latest <see cref="Window"/> samples.</summary>
    internal sealed class OpStats
    {
        public const int Window = 512;
        readonly double[] ring = new double[Window];
        long count;
        double last, max;

        public void Add(double ms)
        {
            lock (ring)
            {
                ring[count % Window] = ms;
                count++;
                last = ms;
                if (ms > max) max = ms;
            }
        }

        public OpSummary Summary(string name)
        {
            double[] sorted;
            long n;
            double l, m;
            lock (ring)
            {
                n = count;
                l = last;
                m = max;
                sorted = ring.AsSpan(0, (int)Math.Min(n, Window)).ToArray();
            }
            Array.Sort(sorted);
            return new OpSummary(name, n, l, Percentile(sorted, 0.5), Percentile(sorted, 0.95), m);
        }

        /// <summary>Nearest-rank percentile of sorted values.</summary>
        internal static double Percentile(double[] sorted, double p) =>
            sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
    }
}

/// <summary>Resource use of the current process at one moment.</summary>
public readonly record struct ProcessSnapshot(
    long TickMs, double CpuMs, long WorkingSet, long PrivateBytes, long ManagedHeap,
    int Gen0, int Gen1, int Gen2, double GcPauseMs, int Threads)
{
    public static ProcessSnapshot Take()
    {
        using var p = Process.GetCurrentProcess();
        return new ProcessSnapshot(Environment.TickCount64, p.TotalProcessorTime.TotalMilliseconds, p.WorkingSet64,
            p.PrivateMemorySize64, GC.GetTotalMemory(false), GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), GC.GetTotalPauseDuration().TotalMilliseconds, p.Threads.Count);
    }

    /// <summary>CPU use between two snapshots, as a share of the whole machine (all cores = 100 %).</summary>
    public static double CpuPercent(ProcessSnapshot before, ProcessSnapshot after)
    {
        long wall = after.TickMs - before.TickMs;
        if (wall <= 0) return 0;
        return Math.Clamp((after.CpuMs - before.CpuMs) / (wall * (double)Environment.ProcessorCount) * 100, 0, 100);
    }

    public void Write(BinaryWriter w)
    {
        w.Write(TickMs); w.Write(CpuMs); w.Write(WorkingSet); w.Write(PrivateBytes); w.Write(ManagedHeap);
        w.Write(Gen0); w.Write(Gen1); w.Write(Gen2); w.Write(GcPauseMs); w.Write(Threads);
    }

    public static ProcessSnapshot Read(BinaryReader r) =>
        new(r.ReadInt64(), r.ReadDouble(), r.ReadInt64(), r.ReadInt64(), r.ReadInt64(),
            r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadDouble(), r.ReadInt32());
}

public sealed record DriveStats(string Root, int Items, long Bytes);

/// <summary>What the search helper reports about itself (it runs elevated, so Bilbo asks rather than probes).</summary>
public sealed record HelperStats(ProcessSnapshot Process, List<DriveStats> Drives, long JournalChanges, List<OpSummary> Operations)
{
    public void Write(BinaryWriter w)
    {
        Process.Write(w);
        w.Write(Drives.Count);
        foreach (var d in Drives) { w.Write(d.Root); w.Write(d.Items); w.Write(d.Bytes); }
        w.Write(JournalChanges);
        w.Write(Operations.Count);
        foreach (var o in Operations) o.Write(w);
    }

    public static HelperStats Read(BinaryReader r)
    {
        var process = ProcessSnapshot.Read(r);
        var drives = new List<DriveStats>();
        for (int i = r.ReadInt32(); i > 0; i--) drives.Add(new DriveStats(r.ReadString(), r.ReadInt32(), r.ReadInt64()));
        long changes = r.ReadInt64();
        var ops = new List<OpSummary>();
        for (int i = r.ReadInt32(); i > 0; i--) ops.Add(OpSummary.Read(r));
        return new HelperStats(process, drives, changes, ops);
    }
}

/// <summary>
/// Measures how late the UI thread answers: every 250 ms it queues a no-op at input priority and times how long it
/// waits. A frozen UI shows up as one long sample. Runs only while someone holds it (the Performance window).
/// </summary>
public sealed class UiLagProbe : IDisposable
{
    public const double HitchMs = 100;
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    readonly Dispatcher dispatcher;
    readonly Timer timer;
    readonly Queue<(long Tick, double Ms)> recent = new();
    int waiting;

    public UiLagProbe(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        timer = new Timer(_ => Probe(), null, Interval, Interval);
    }

    public double Last { get; private set; }
    public int Hitches { get; private set; }

    /// <summary>Longest delay in the last minute.</summary>
    public double WorstLastMinute
    {
        get { lock (recent) return recent.Count == 0 ? 0 : recent.Max(s => s.Ms); }
    }

    public void Reset()
    {
        lock (recent) recent.Clear();
        Hitches = 0;
    }

    void Probe()
    {
        if (Interlocked.Exchange(ref waiting, 1) == 1) return; // previous probe still queued: the UI is busy
        long start = Stopwatch.GetTimestamp();
        dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            double ms = Perf.Since(start);
            long now = Environment.TickCount64;
            lock (recent)
            {
                recent.Enqueue((now, ms));
                while (recent.Count > 0 && now - recent.Peek().Tick > 60_000) recent.Dequeue();
            }
            Last = ms;
            if (ms >= HitchMs) Hitches++;
            Volatile.Write(ref waiting, 0);
        });
    }

    public void Dispose() => timer.Dispose();
}
