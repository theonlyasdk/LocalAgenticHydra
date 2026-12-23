// Opt-in sandboxed shell command runner backed by Win32 ProcessJob with timeout and output caps.
using System.Diagnostics;
using System.Text;
using LocalAgenticHydra.Runtime;

namespace LocalAgenticHydra.Tools;

public static class ShellTool
{
    private const int MaxStreamChars = 16 * 1024;

    public static async Task<string> RunCommandAsync(
        string workspaceRoot,
        string command,
        int timeoutSeconds,
        bool turbo,
        Func<string, string, bool> confirm,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Command is required.");
        Directory.CreateDirectory(workspaceRoot);
        var fullRoot = Path.GetFullPath(workspaceRoot);

        // Always confirm shell commands unless the user explicitly selected Turbo mode.
        if (!turbo)
        {
            if (confirm == null)
                throw new UnauthorizedAccessException("Shell commands require confirmation.");
            if (!confirm("Allow shell command?", $"Run in '{fullRoot}':\n\n{command}"))
                return "Cancelled by user.";
        }

        var timeout = Math.Clamp(timeoutSeconds <= 0 ? 20 : timeoutSeconds, 3, 120);
        var psi = new ProcessStartInfo("powershell.exe")
        {
            WorkingDirectory = fullRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);

        using var job = new ProcessJob();
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
        job.Attach(proc);

        var sw = Stopwatch.StartNew();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        var outTask = ReadBoundedAsync(proc.StandardOutput, stdout, MaxStreamChars, ct);
        var errTask = ReadBoundedAsync(proc.StandardError, stderr, MaxStreamChars, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));

        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            ProcessJob.KillTree(proc);
        }
        catch (OperationCanceledException)
        {
            ProcessJob.KillTree(proc);
            throw;
        }

        try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { }

        sw.Stop();
        var sb = new StringBuilder();
        sb.Append($"Exit code: {(timedOut ? "TIMEOUT" : proc.ExitCode)} ({sw.Elapsed.TotalSeconds:0.0}s)");
        if (timedOut) sb.Append($" — killed after {timeout}s.");
        if (stdout.Length > 0) sb.Append("\n\nSTDOUT:\n").Append(stdout.ToString().TrimEnd());
        if (stderr.Length > 0) sb.Append("\n\nSTDERR:\n").Append(stderr.ToString().TrimEnd());
        if (stdout.Length == 0 && stderr.Length == 0) sb.Append("\n(no output)");
        return sb.ToString();
    }

    private static async Task ReadBoundedAsync(StreamReader reader, StringBuilder dest, int maxChars, CancellationToken ct)
    {
        var buf = new char[2048];
        var truncated = false;
        while (true)
        {
            var n = await reader.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (dest.Length < maxChars)
            {
                var take = Math.Min(n, maxChars - dest.Length);
                dest.Append(buf, 0, take);
                if (take < n) truncated = true;
            }
            else truncated = true;
        }
        if (truncated) dest.Append("\n... (output truncated)");
    }
}
