using System.IO;
using Bilbo.Controls;
using Bilbo.Services;

namespace Bilbo.Tests;

public class GitTests
{
    [Theory]
    [InlineData("fix bug", "\"fix bug\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir\", @"""C:\dir\\""")]
    [InlineData(@"a\\""b", @"""a\\\\\""b""")]
    [InlineData("", "\"\"")]
    public void Quote_follows_windows_argument_rules(string arg, string expected) => Assert.Equal(expected, Git.Quote(arg));

    [Fact]
    public void Fill_puts_the_value_in_as_one_argument() =>
        Assert.Equal("commit -a -m \"fix: a & b\"", Git.Fill("commit -a -m {input}", "fix: a & b"));

    [Fact]
    public void Every_input_command_has_an_ellipsis_label()
    {
        foreach (var c in GitPane.Commands)
            Assert.Equal(c.Arguments.Contains("{input}"), c.Label.EndsWith('…'));
    }

    [Fact]
    public async Task RunAsync_streams_output_and_returns_the_exit_code()
    {
        var git = Git.Find();
        if (git == null) return; // nothing to run on a machine without git
        var lines = new List<string>();
        int code = await Git.RunAsync(git, Path.GetTempPath(), "--version", l => { lock (lines) lines.Add(l); }, CancellationToken.None);
        Assert.Equal(0, code);
        Assert.Contains(lines, l => l.StartsWith("git version"));
    }

    [Fact]
    public void ParseStatus_reads_branch_counts_renames_and_new_files()
    {
        var st = GitData.ParseStatus("## master...origin/master [ahead 1, behind 2]\0 M a b.cs\0R  new.cs\0old.cs\0?? café.txt\0");
        Assert.Equal(("master", "origin/master", 1, 2), (st.Branch, st.Upstream, st.Ahead, st.Behind));
        Assert.Equal(["a b.cs", "new.cs", "café.txt"], st.Entries.Select(e => e.Path));
        Assert.True(st.Entries[0].CanUndo);
        Assert.False(st.Entries[1].CanUndo); // a rename's new path isn't in HEAD
        Assert.True(st.Entries[2].Untracked);
        Assert.False(st.Entries[2].CanUndo);
    }

    [Theory]
    [InlineData("## No commits yet on main", "main", true, false)]
    [InlineData("## HEAD (no branch)", "HEAD", false, true)]
    public void ParseStatus_reads_unusual_heads(string header, string branch, bool noCommits, bool detached)
    {
        var st = GitData.ParseStatus(header + "\0");
        Assert.Equal((branch, noCommits, detached, (string?)null), (st.Branch, st.NoCommits, st.Detached, st.Upstream));
    }

    [Fact]
    public void Added_files_cannot_be_undone() =>
        Assert.False(GitData.ParseStatus("A  new.cs\0").Entries[0].CanUndo); // restore from HEAD would delete it

    [Fact]
    public void ParseNumstat_reads_binary_files_and_renames()
    {
        var files = GitData.ParseNumstat("3\t1\ta.cs\0-\t-\tlogo.png\0" + "2\t0\t\0old.cs\0new.cs\0");
        Assert.Equal(["a.cs", "logo.png", "new.cs"], files.Select(f => f.Path));
        Assert.Equal((3, 1), (files[0].Added, files[0].Deleted));
        Assert.Null(files[1].Added);
        Assert.Equal("binary", files[1].Note);
    }

    [Fact]
    public void ParseLog_reads_refs_and_bodies()
    {
        var log = GitData.ParseLog("h1\u001fs1\u001fAnn\u001f2 days ago\u001fHEAD -> master, tag: v1, origin/master\u001fFix it\u001fWhy\n\0"
            + "\nh2\u001fs2\u001fbob\u001f3 days ago\u001f\u001fStart\u001f\0");
        Assert.Equal(2, log.Count);
        Assert.Equal(["master", "v1", "origin/master"], log[0].Refs);
        Assert.Equal(("Fix it", "Why", true, false), (log[0].Subject, log[0].Body, log[0].First, log[0].Last));
        Assert.Equal(("B", false, true), (log[1].Initial, log[1].HasBody, log[1].Last));
    }

    [Fact]
    public void ParseBranches_uses_full_names_and_skips_remote_head()
    {
        var b = GitData.ParseBranches("refs/heads/master\u001fmaster\u001fabc\u001fMsg\u001f1 day ago\u001f*\u001f0 0\n"
            + "refs/remotes/bilbo/main\u001fheads/main\u001fdef\u001fMsg\u001f2 days ago\u001f \u001f20 21\n"
            + "refs/remotes/origin/HEAD\u001forigin\u001fdef\u001fMsg\u001f2 days ago\u001f \u001f0 0\n");
        Assert.Equal(2, b.Count);
        Assert.True(b[0].IsHead && b[0].Same is false);
        Assert.Equal(("bilbo/main", "main", "↓ 20", "↑ 21"), (b[1].Name, b[1].LocalName, b[1].AheadText, b[1].BehindText));
    }

    [Fact]
    public void ParseDiff_numbers_lines_by_the_new_file()
    {
        var lines = GitData.ParseDiff("diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -10,3 +10,3 @@ class A\n keep\n-old\n+new\n keep\n", 100);
        Assert.Equal([DiffKind.Hunk, DiffKind.Context, DiffKind.Delete, DiffKind.Add, DiffKind.Context], lines.Select(l => l.Kind));
        Assert.Equal(["", "10", "11", "11", "12"], lines.Select(l => l.Number));
        Assert.Equal("Line 10 · class A", lines[0].Text);
        Assert.Equal(DiffKind.Note, GitData.ParseDiff("@@ -1 +1 @@\n+a\n+b\n+c\n", 2).Last().Kind); // capped
    }

    [Fact]
    public async Task CaptureAsync_keeps_stderr_apart()
    {
        var git = Git.Find();
        if (git == null) return;
        var r = await Git.CaptureAsync(git, Path.GetTempPath(), ["rev-parse", "--verify", "no-such-ref-é"], CancellationToken.None);
        Assert.NotEqual(0, r.Code);
        Assert.Equal("", r.Out.Trim());
        Assert.NotEqual("", r.Err.Trim());
    }

    [Fact]
    public void Switch_on_a_remote_branch_names_the_local_branch_and_uses_the_full_ref()
    {
        var remote = new GitBranch("refs/remotes/bilbo/main", "bilbo/main", "abc", "Msg", "now", false, true, null, null);
        Assert.Equal("switch -c \"main\" --track \"refs/remotes/bilbo/main\"", remote.SwitchArguments);
        var local = new GitBranch("refs/heads/my branch", "my branch", "abc", "Msg", "now", false, false, null, null);
        Assert.Equal("switch \"my branch\"", local.SwitchArguments);
    }
}
