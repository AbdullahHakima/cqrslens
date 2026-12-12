using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace CqrsLens;

/// <summary>
/// Reads commit history for a folder with one <c>git log</c>. Never throws for a missing git, a folder outside a
/// repository, a refused repository or a timeout: the result carries the reason instead. See docs/design/hotspots.md.
/// </summary>
public static class GitChurnReader {
    private const string CommitMarker = "\u001e";
    private const char FieldSeparator = '\u001f';
    internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public static GitChurnResult Read(string root, string since) {
        var shallow = RunGit(root, ["rev-parse", "--is-shallow-repository"], out var shallowText, out var failure);
        if (!shallow) return new GitChurnResult(null, failure);
        var isShallow = shallowText.Trim() == "true";
        var args = new List<string> {
            "-c", "core.quotepath=off", "log", "--no-merges", "--no-renames", "--relative", $"--since={since}",
            $"--format={CommitMarker}%H{FieldSeparator}%aE", "--name-only", "--", ".",
        };
        if (!RunGit(root, args, out var log, out failure)) return new GitChurnResult(null, failure);
        return new GitChurnResult(Parse(log, isShallow), null);
    }

    internal static GitChurn Parse(string log, bool isShallow) {
        var files = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var authors = new Dictionary<string, string>(StringComparer.Ordinal);
        string? commit = null;
        foreach (var raw in log.Split('\n')) {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(CommitMarker, StringComparison.Ordinal)) {
                var fields = line[CommitMarker.Length..].Split(FieldSeparator);
                commit = fields[0];
                authors[commit] = fields.Length > 1 ? fields[1] : "";
            } else if (commit is not null && line.Length > 0) {
                if (!files.TryGetValue(line, out var set)) files[line] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(commit);
            }
        }
        return new GitChurn {
            CommitsByFile = files.ToDictionary(kv => kv.Key, kv => (IReadOnlySet<string>)kv.Value, StringComparer.Ordinal),
            AuthorByCommit = authors, IsShallow = isShallow,
        };
    }

    private static bool RunGit(string root, IReadOnlyList<string> args, out string stdout, out string? failure) {
        stdout = ""; failure = null;
        var info = new ProcessStartInfo("git") {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        try {
            using var process = Process.Start(info)!;
            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(Timeout)) {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                failure = "git did not finish within 2 minutes";
                return false;
            }
            process.WaitForExit();
            stdout = outputTask.GetAwaiter().GetResult();
            if (process.ExitCode == 0) return true;
            var message = errorTask.GetAwaiter().GetResult().Trim();
            failure = message.Contains("not a git repository", StringComparison.OrdinalIgnoreCase) ? "the folder is not inside a git repository"
                : $"git failed: {(message.Length == 0 ? $"exit code {process.ExitCode}" : message.Split('\n')[0])}";
            return false;
        } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) {
            failure = ex is Win32Exception ? "git is not installed or not on PATH" : $"git could not run: {ex.Message}";
            return false;
        }
    }
}
