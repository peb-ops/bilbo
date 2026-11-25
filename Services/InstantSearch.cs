using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace Bilbo.Services;

public sealed record SearchResult(int Total, int Milliseconds, List<IndexHit> Hits);

/// <summary>
/// Bilbo's side of instant search. Creates a current-user-only pipe, starts the elevated indexer helper
/// (one UAC prompt per session), checks that the process that connected is that helper, and forwards queries.
/// Bilbo itself stays unelevated, so drag and drop and shell menus keep working.
/// </summary>
public sealed class InstantSearch : IDisposable
{
    public enum State { Off, Starting, Running, Failed }

    const int ERROR_CANCELLED = 1223;

    readonly SynchronizationContext? ui = SynchronizationContext.Current;
    readonly object writeGate = new();
    readonly Dictionary<int, TaskCompletionSource<SearchResult?>> pending = new();
    NamedPipeServerStream? pipe;
    BinaryWriter? writer;
    int lastId;
    TaskCompletionSource<HelperStats?>? statsWaiter;

    public State Current { get; private set; } = State.Off;
    public string StatusText { get; private set; } = "";
    public int Items { get; private set; }
    /// <summary>True once every drive has been read; queries before that see what's indexed so far.</summary>
    public bool Ready { get; private set; }

    /// <summary>Status changed. Raised on the thread that created this object.</summary>
    public event Action? Changed;

    public async Task<bool> StartAsync()
    {
        if (Current is State.Running or State.Starting) return Current == State.Running;
        Set(State.Starting, "Waiting for admin permission…");

        var name = "Bilbo.Index." + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                                               PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process helper;
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            psi.ArgumentList.Add("--indexer");
            psi.ArgumentList.Add(name);
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            helper = Process.Start(psi)!;
        }
        catch (Win32Exception ex)
        {
            server.Dispose();
            Set(State.Failed, ex.NativeErrorCode == ERROR_CANCELLED ? "Admin permission was declined" : ex.Message);
            return false;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await server.WaitForConnectionAsync(timeout.Token);
            // Only talk to the helper we started.
            if (!IndexProtocol.GetNamedPipeClientProcessId(server.SafePipeHandle, out uint client) || client != helper.Id)
                throw new IOException("An unexpected process connected to the search pipe.");
        }
        catch (Exception ex)
        {
            server.Dispose();
            Set(State.Failed, ex is OperationCanceledException ? "The search helper did not start" : ex.Message);
            return false;
        }

        pipe = server;
        writer = new BinaryWriter(server);
        Set(State.Running, "Indexing…");
        _ = Task.Run(ReadLoop);
        return true;
    }

    /// <summary>Best matches for <paramref name="text"/>, or null if a newer query replaced this one or the helper is gone.</summary>
    public Task<SearchResult?> QueryAsync(string text, bool includeHidden, int max)
    {
        if (Current != State.Running || writer == null) return Task.FromResult<SearchResult?>(null);
        var tcs = new TaskCompletionSource<SearchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id;
        lock (pending)
        {
            foreach (var old in pending.Values) old.TrySetResult(null); // only the latest query matters
            pending.Clear();
            id = ++lastId;
            pending[id] = tcs;
        }
        try
        {
            lock (writeGate)
            {
                writer.Write(IndexProtocol.Query);
                writer.Write(id);
                writer.Write(text);
                writer.Write(includeHidden);
                writer.Write(max);
                writer.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Stopped("The search helper stopped");
        }
        return tcs.Task;
    }

    /// <summary>The helper's resource use and timings, or null if it isn't running or doesn't answer within 2 s.</summary>
    public async Task<HelperStats?> StatsAsync()
    {
        var w = writer;
        if (Current != State.Running || w == null) return null;
        var tcs = new TaskCompletionSource<HelperStats?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref statsWaiter, tcs)?.TrySetResult(null);
        try
        {
            lock (writeGate)
            {
                w.Write(IndexProtocol.StatsRequest);
                w.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Stopped("The search helper stopped");
            return null;
        }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(2000));
        if (done != tcs.Task) Interlocked.CompareExchange(ref statsWaiter, null, tcs);
        return done == tcs.Task ? tcs.Task.Result : null;
    }

    void ReadLoop()
    {
        try
        {
            using var reader = new BinaryReader(pipe!);
            while (true)
            {
                byte type = reader.ReadByte();
                if (type == IndexProtocol.Status)
                {
                    var text = reader.ReadString();
                    int items = reader.ReadInt32();
                    bool ready = reader.ReadBoolean();
                    Post(() => { Items = items; Ready = ready; StatusText = text; Changed?.Invoke(); });
                }
                else if (type == IndexProtocol.Results)
                {
                    int id = reader.ReadInt32(), total = reader.ReadInt32(), ms = reader.ReadInt32(), n = reader.ReadInt32();
                    var hits = new List<IndexHit>(n);
                    for (int i = 0; i < n; i++) hits.Add(new IndexHit(reader.ReadString(), (FileAttributes)reader.ReadUInt32()));
                    TaskCompletionSource<SearchResult?>? tcs;
                    lock (pending) pending.Remove(id, out tcs);
                    tcs?.TrySetResult(new SearchResult(total, ms, hits));
                }
                else if (type == IndexProtocol.Stats)
                {
                    var stats = HelperStats.Read(reader);
                    Interlocked.Exchange(ref statsWaiter, null)?.TrySetResult(stats);
                }
                else
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException) { }
        Post(() => Stopped("The search helper stopped"));
    }

    void Stopped(string message)
    {
        if (Current != State.Running) return;
        lock (pending)
        {
            foreach (var t in pending.Values) t.TrySetResult(null);
            pending.Clear();
        }
        Interlocked.Exchange(ref statsWaiter, null)?.TrySetResult(null);
        pipe?.Dispose();
        pipe = null;
        writer = null;
        Set(State.Failed, message);
    }

    void Set(State state, string text)
    {
        Current = state;
        StatusText = text;
        if (state != State.Running) { Ready = false; Items = 0; }
        Changed?.Invoke();
    }

    void Post(Action action)
    {
        if (ui != null) ui.Post(_ => action(), null);
        else action();
    }

    /// <summary>Closing the pipe makes the helper exit.</summary>
    public void Dispose()
    {
        var p = pipe;
        pipe = null;
        writer = null;
        Current = State.Off;
        p?.Dispose();
    }
}
