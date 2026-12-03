using System.Diagnostics;
using System.IO;
using System.Text;

namespace Bilbo.Services;

/// <summary>Runs the installed git.exe; Bilbo bundles no git of its own.</summary>
public static class Git
{
    public const string DownloadPage = "https://git-scm.com/download/win";

    /// <summary>Full path of git.exe, or null when git is not installed.</summary>
    public static string? Find()
    {
        // The installer's default folders come first: right after a fresh install this process still has the old PATH.
        string[] known =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe"),
        ];
        foreach (var path in known)
            if (File.Exists(path)) return path;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var path = Path.Combine(dir.Trim().Trim('"'), "git.exe");
                if (File.Exists(path)) return path;
            }
            catch (ArgumentException) { } // malformed PATH entry
        }
        return null;
    }

    /// <summary>
    /// Runs <c>git &lt;arguments&gt;</c> in <paramref name="workDir"/>, streaming output lines to <paramref name="output"/>.
    /// Cancelling kills git and everything it started. Returns git's exit code.
    /// </summary>
    public static async Task<int> RunAsync(string git, string workDir, string arguments, Action<string> output, CancellationToken token)
    {
        var psi = StartInfo(git, workDir);
        psi.Arguments = arguments;
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) output(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) output(e.Data); };
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } // already exited
            throw;
        }
        return process.ExitCode;
    }

    /// <summary>
    /// Runs a read-only git command and returns its stdout and stderr separately, for parsing. Arguments are passed
    /// one by one, so paths and branch names need no quoting.
    /// </summary>
    public static async Task<(int Code, string Out, string Err)> CaptureAsync(string git, string workDir, IEnumerable<string> arguments, CancellationToken token)
    {
        var psi = StartInfo(git, workDir);
        foreach (var a in (string[])["-c", "core.quotepath=false", .. arguments]) psi.ArgumentList.Add(a);
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // a status refresh must not take the index lock a running commit needs
        using var process = new Process { StartInfo = psi };
        process.Start();
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
    }

    /// <summary>git with all its output read by Bilbo, as UTF-8, and nothing to type into.</summary>
    static ProcessStartInfo StartInfo(string git, string workDir)
    {
        var psi = new ProcessStartInfo(git)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // No console to answer in: fail instead of waiting forever. Git Credential Manager still shows its own sign-in window.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return psi;
    }

    /// <summary>Puts <paramref name="value"/> into <paramref name="template"/>'s {input} as one command-line argument.</summary>
    public static string Fill(string template, string value) => template.Replace("{input}", Quote(value));

    /// <summary>Quotes one argument the way Windows programs split command lines (CommandLineToArgvW rules).</summary>
    public static string Quote(string arg)
    {
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            // Backslashes before a quote must be doubled, plus one to escape the quote itself.
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            slashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', slashes * 2); // before the closing quote
        return sb.Append('"').ToString();
    }

    /// <summary>Path of winget.exe (the Windows package manager), or null when it isn't available.</summary>
    public static string? FindWinget()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Installs Git for Windows with winget in a visible console, so the user sees progress and the permission prompt.</summary>
    public static async Task<bool> InstallAsync(string winget)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = true,
            Arguments = $"/c \"\"{winget}\" install --id Git.Git -e --source winget --accept-package-agreements --accept-source-agreements" +
                        " || pause\"", // keep the window open on failure so the error can be read
        };
        using var process = Process.Start(psi);
        if (process == null) return false;
        await process.WaitForExitAsync();
        return Find() != null;
    }
}
