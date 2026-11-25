using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Bilbo.Services;

/// <summary>
/// Pipe messages between Bilbo and its indexer helper. BinaryWriter framing, one message per flush.
/// Bilbo → helper: Query(id, text, includeHidden, max) and StatsRequest.
/// Helper → Bilbo: Status(text, items, ready), Results(id, total, ms, hits) and Stats(<see cref="HelperStats"/>).
/// </summary>
static class IndexProtocol
{
    // Bilbo → helper
    public const byte Query = 1;
    public const byte StatsRequest = 2;
    // Helper → Bilbo
    public const byte Status = 1;
    public const byte Results = 2;
    public const byte Stats = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
}

/// <summary>
/// The elevated helper (<c>Bilbo.exe --indexer &lt;pipe&gt; &lt;bilbo pid&gt;</c>). It connects to the pipe
/// Bilbo created (current-user only), checks that the pipe belongs to the Bilbo that started it, reads the MFT of
/// every local NTFS drive, follows their change journals, and answers name queries. It only reads; it exits as
/// soon as Bilbo closes the pipe.
/// </summary>
public sealed class IndexerHost
{
    const int MaxResults = 1000;
    static readonly TimeSpan JournalInterval = TimeSpan.FromSeconds(1);

    readonly Stream pipe;
    readonly BinaryWriter writer;
    readonly object writeGate = new();
    readonly object indexGate = new();
    readonly List<FileIndex> indexes = new();
    readonly List<NtfsVolume> followed = new(); // under indexGate; for the change count in stats
    readonly CancellationTokenSource stop = new();

    IndexerHost(Stream pipe)
    {
        this.pipe = pipe;
        writer = new BinaryWriter(pipe);
    }

    public static int Run(string pipeName, int bilboPid)
    {
        // Asynchronous handle: on a synchronous one Windows serializes I/O, so status writes from the indexing
        // thread would wait behind the query loop's pending read (deadlock).
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(15_000);
        // Only serve the Bilbo process that launched us.
        if (!IndexProtocol.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint server) || server != bilboPid) return 2;
        new IndexerHost(pipe).Serve();
        return 0;
    }

    void Serve()
    {
        var builder = new Thread(BuildAndFollow) { IsBackground = true, Name = "Indexer" };
        builder.Start();
        try
        {
            using var reader = new BinaryReader(pipe);
            while (true)
            {
                byte type = reader.ReadByte();
                if (type == IndexProtocol.Query)
                {
                    int id = reader.ReadInt32();
                    string text = reader.ReadString();
                    bool hidden = reader.ReadBoolean();
                    int max = Math.Clamp(reader.ReadInt32(), 1, MaxResults);
                    Answer(id, new IndexQuery(text, hidden), max);
                }
                else if (type == IndexProtocol.StatsRequest) SendStats();
                else return;
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
            // Bilbo closed the pipe (or exited): we're done.
        }
        finally
        {
            stop.Cancel();
        }
    }

    void Answer(int id, IndexQuery query, int max)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        List<FileIndex> snapshot;
        lock (indexGate) snapshot = indexes.ToList();
        var hits = new List<IndexHit>();
        int total = 0;
        foreach (var index in snapshot)
        {
            var (h, t) = index.Search(query, max);
            hits.AddRange(h);
            total += t;
        }
        hits.Sort((a, b) => a.Score.CompareTo(b.Score));
        if (hits.Count > max) hits.RemoveRange(max, hits.Count - max);
        Perf.Record(Perf.IndexSearch, watch.Elapsed.TotalMilliseconds);

        lock (writeGate)
        {
            writer.Write(IndexProtocol.Results);
            writer.Write(id);
            writer.Write(total);
            writer.Write((int)watch.ElapsedMilliseconds);
            writer.Write(hits.Count);
            foreach (var h in hits)
            {
                writer.Write(h.Path);
                writer.Write((uint)h.Attributes);
            }
            writer.Flush();
        }
    }

    void SendStats()
    {
        HelperStats stats;
        lock (indexGate)
            stats = new HelperStats(ProcessSnapshot.Take(),
                indexes.Select(i => new DriveStats(i.Root, i.Count, i.ApproxBytes)).ToList(),
                followed.Sum(v => v.ChangesApplied), Perf.Summaries());
        lock (writeGate)
        {
            writer.Write(IndexProtocol.Stats);
            stats.Write(writer);
            writer.Flush();
        }
    }

    void SendStatus(string text, bool ready)
    {
        int items;
        lock (indexGate) items = indexes.Sum(i => i.Count);
        try
        {
            lock (writeGate)
            {
                writer.Write(IndexProtocol.Status);
                writer.Write(text);
                writer.Write(items);
                writer.Write(ready);
                writer.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { stop.Cancel(); }
    }

    void BuildAndFollow()
    {
        var token = stop.Token;
        var volumes = new List<(NtfsVolume Volume, FileIndex Index)>();
        var failed = new List<string>();
        foreach (var root in NtfsVolume.IndexableRoots())
        {
            if (token.IsCancellationRequested) return;
            try
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                var volume = new NtfsVolume(root);
                var index = new FileIndex(root, volume.RootFrn);
                lock (indexGate) indexes.Add(index); // searchable while it fills
                long lastReport = 0;
                volume.ReadAll(index, n =>
                {
                    if (Environment.TickCount64 - lastReport < 250) return;
                    lastReport = Environment.TickCount64;
                    SendStatus($"Indexing {root.TrimEnd('\\')}…", ready: false);
                }, token);
                Perf.Record(Perf.IndexBuild(root), Perf.Since(started));
                volumes.Add((volume, index));
                lock (indexGate) followed.Add(volume);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { failed.Add(root.TrimEnd('\\')); }
        }
        var drives = string.Join(", ", volumes.Select(v => v.Volume.Root.TrimEnd('\\')));
        var note = failed.Count > 0 ? $" (could not read {string.Join(", ", failed)})" : "";
        SendStatus(volumes.Count > 0 ? $"Indexed {drives}{note}" : $"No NTFS drives could be indexed{note}", ready: true);

        // Follow changes. A reset or wrapped journal means re-reading that volume.
        while (!token.WaitHandle.WaitOne(JournalInterval))
        {
            long check = System.Diagnostics.Stopwatch.GetTimestamp();
            for (int i = 0; i < volumes.Count; i++)
            {
                var (volume, index) = volumes[i];
                try
                {
                    if (volume.ApplyChanges(index)) continue;
                    var fresh = new FileIndex(volume.Root, volume.RootFrn);
                    volume.ReadAll(fresh, null, token);
                    lock (indexGate) indexes[indexes.IndexOf(index)] = fresh;
                    volumes[i] = (volume, fresh);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception) { /* transient; try again next round */ }
            }
            Perf.Record(Perf.JournalCheck, Perf.Since(check));
        }
        foreach (var (volume, _) in volumes) volume.Dispose();
    }
}
