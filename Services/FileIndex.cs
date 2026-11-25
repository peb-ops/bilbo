using System.IO;
using System.IO.Enumeration;

namespace Bilbo.Services;

/// <summary>One search result: full path plus attributes (directory, hidden, ...). Lower score = better match.</summary>
public readonly record struct IndexHit(string Path, FileAttributes Attributes, int Score = 0)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
}

/// <summary>
/// Instant-search query. Space-separated terms must all match the name (AND). A term with * or ? is a
/// wildcard for the whole name; any other term matches anywhere in the name. Case-insensitive.
/// </summary>
public sealed class IndexQuery
{
    readonly string[] plain;
    readonly string[] wildcards;

    public IndexQuery(string text, bool includeHidden = true)
    {
        var terms = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        plain = terms.Where(t => t.IndexOfAny(['*', '?']) < 0).ToArray();
        wildcards = terms.Where(t => t.IndexOfAny(['*', '?']) >= 0).ToArray();
        First = terms.FirstOrDefault() ?? "";
        Whole = (text ?? "").Trim();
        IncludeHidden = includeHidden;
    }

    public bool IsEmpty => plain.Length == 0 && wildcards.Length == 0;
    public bool IncludeHidden { get; }
    internal string First { get; }
    internal string Whole { get; }

    public bool Matches(ReadOnlySpan<char> name)
    {
        foreach (var t in plain)
            if (!name.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var w in wildcards)
            if (!FileSystemName.MatchesWin32Expression(w, name, ignoreCase: true)) return false;
        return true;
    }

    /// <summary>Lower is better: exact name, then names starting with the first term, then the rest.</summary>
    internal int Rank(ReadOnlySpan<char> name) =>
        name.Equals(Whole, StringComparison.OrdinalIgnoreCase) ? 0 :
        name.StartsWith(First, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
}

/// <summary>
/// In-memory name index of one NTFS volume, keyed by file reference number (FRN) like the MFT itself.
/// Names live in one shared char buffer (no string per entry) so millions of entries stay compact.
/// Thread-safe: every public member takes the same lock.
/// </summary>
public sealed class FileIndex
{
    struct Entry
    {
        public ulong Frn, Parent;
        public int NameStart;
        public int NameLength;
        public uint Attributes;
        public bool Alive;
    }

    const uint HiddenOrSystem = (uint)(FileAttributes.Hidden | FileAttributes.System);
    /// <summary>Matches kept for ranking per search; the total is still counted beyond this.</summary>
    const int MaxRanked = 20_000;

    readonly object gate = new();
    readonly Dictionary<ulong, int> byFrn = new();
    Entry[] entries = new Entry[1024];
    char[] names = new char[16 * 1024];
    int entryCount, nameLength, alive;

    /// <param name="root">Volume root, e.g. "C:\".</param>
    /// <param name="rootFrn">FRN of the root folder (its entries' parent).</param>
    public FileIndex(string root, ulong rootFrn)
    {
        Root = root.EndsWith('\\') ? root : root + "\\";
        RootFrn = rootFrn;
    }

    public string Root { get; }
    public ulong RootFrn { get; }

    public int Count { get { lock (gate) return alive; } }

    /// <summary>Approximate memory use: entry table, name buffer and the FRN lookup (about 28 bytes per slot).</summary>
    public long ApproxBytes
    {
        get
        {
            lock (gate)
                return (long)entries.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<Entry>()
                       + (long)names.Length * sizeof(char) + (long)byFrn.EnsureCapacity(0) * 28;
        }
    }

    /// <summary>Adds an entry, or updates it (rename, move, attribute change) if the FRN is known.</summary>
    public void Set(ulong frn, ulong parent, string name, uint attributes)
    {
        if (frn == RootFrn) return;
        lock (gate)
        {
            if (byFrn.TryGetValue(frn, out int i))
            {
                ref var e = ref entries[i];
                if (!names.AsSpan(e.NameStart, e.NameLength).SequenceEqual(name))
                    (e.NameStart, e.NameLength) = AppendName(name); // old text stays as garbage; renames are rare
                e.Parent = parent;
                e.Attributes = attributes;
                if (!e.Alive) { e.Alive = true; alive++; }
                return;
            }
            if (entryCount == entries.Length) Array.Resize(ref entries, entries.Length * 2);
            var (start, length) = AppendName(name);
            entries[entryCount] = new Entry { Frn = frn, Parent = parent, NameStart = start, NameLength = length, Attributes = attributes, Alive = true };
            byFrn[frn] = entryCount++;
            alive++;
        }
    }

    public void Remove(ulong frn)
    {
        lock (gate)
        {
            if (!byFrn.Remove(frn, out int i)) return;
            if (entries[i].Alive) alive--;
            entries[i].Alive = false;
        }
    }

    /// <summary>Full path of an entry, or null if it (or one of its parents) is unknown.</summary>
    public string? PathOf(ulong frn)
    {
        lock (gate) return byFrn.TryGetValue(frn, out int i) ? BuildPath(i) : null;
    }

    /// <summary>
    /// Best <paramref name="max"/> matches (exact name, then prefix, then substring; shorter names first)
    /// and the total number of matches.
    /// </summary>
    public (List<IndexHit> Hits, int Total) Search(IndexQuery query, int max, CancellationToken token = default)
    {
        var hits = new List<IndexHit>();
        if (query.IsEmpty || max <= 0) return (hits, 0);
        lock (gate)
        {
            var found = new List<(int Rank, int Length, int Index)>();
            int total = 0;
            var e = entries;
            var buffer = names;
            int count = entryCount;
            // Partitioned parallel scan; each partition keeps its own list, merged afterwards.
            int parts = Math.Clamp(Environment.ProcessorCount, 1, 8);
            int size = (count + parts - 1) / Math.Max(1, parts);
            var partial = new List<(int, int, int)>[parts];
            var totals = new int[parts];
            Parallel.For(0, parts, new ParallelOptions { CancellationToken = token }, p =>
            {
                var local = new List<(int, int, int)>();
                int from = p * size, to = Math.Min(count, from + size);
                for (int i = from; i < to; i++)
                {
                    ref var x = ref e[i];
                    if (!x.Alive) continue;
                    if (!query.IncludeHidden && (x.Attributes & HiddenOrSystem) != 0) continue;
                    var name = buffer.AsSpan(x.NameStart, x.NameLength);
                    if (!query.Matches(name)) continue;
                    totals[p]++;
                    if (local.Count < MaxRanked) local.Add((query.Rank(name), x.NameLength, i));
                    if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                }
                partial[p] = local;
            });
            foreach (var list in partial) if (list != null) found.AddRange(list);
            total = totals.Sum();
            found.Sort();
            foreach (var (rank, length, i) in found)
            {
                if (hits.Count >= max) break;
                var path = BuildPath(i);
                if (path != null) hits.Add(new IndexHit(path, (FileAttributes)entries[i].Attributes, rank * 65536 + Math.Min(length, 65535)));
            }
            return (hits, total);
        }
    }

    (int Start, int Length) AppendName(string name)
    {
        if (nameLength + name.Length > names.Length)
            Array.Resize(ref names, Math.Max(names.Length * 2, nameLength + name.Length));
        name.CopyTo(0, names, nameLength, name.Length);
        int start = nameLength;
        nameLength += name.Length;
        return (start, name.Length);
    }

    /// <summary>Walks up the parents to the root. Null for orphans (parent not indexed, e.g. inside $Extend).</summary>
    string? BuildPath(int index)
    {
        Span<int> chain = stackalloc int[256];
        int depth = 0;
        int i = index;
        while (true)
        {
            if (depth == chain.Length) return null; // cycle or absurd depth
            chain[depth++] = i;
            var parent = entries[i].Parent;
            if (parent == RootFrn) break;
            if (!byFrn.TryGetValue(parent, out i) || !entries[i].Alive) return null;
        }
        var sb = new System.Text.StringBuilder(Root, 128);
        for (int d = depth - 1; d >= 0; d--)
        {
            ref var x = ref entries[chain[d]];
            sb.Append(names, x.NameStart, x.NameLength);
            if (d > 0) sb.Append('\\');
        }
        return sb.ToString();
    }
}
