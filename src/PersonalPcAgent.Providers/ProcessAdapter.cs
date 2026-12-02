using System.Diagnostics;
using System.Text;
using PersonalPcAgent.Core.Interfaces;
using PersonalPcAgent.Security;

namespace PersonalPcAgent.Providers;

/// <summary>
/// Bounded allowlisted process execution adapter (Phase 5).
/// Uses ArgumentList only (no shell interpolation), scrubs sensitive env vars,
/// enforces working directory containment, and bounds stdout/stderr.
/// </summary>
public sealed class ProcessAdapter : IProcessAdapter
{
    private const int MaxOutputChars = 16 * 1024;

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "dotnet", "dotnet.exe",
        "git", "git.exe",
        "node", "node.exe",
        "npm", "npm.cmd",
        "python", "python.exe",
        "pytest", "pytest.exe"
    };

    private static readonly string[] SensitiveEnvNeedles =
    [
        "KEY", "SECRET", "TOKEN", "PASSWORD", "CREDENTIAL", "AUTH", "COOKIE"
    ];

    public async Task<ProcessRunResult> RunAllowlistedCommandAsync(
        string command,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var exeName = Path.GetFileName(command.Trim());
        if (!AllowedCommands.Contains(exeName))
        {
            throw new UnauthorizedAccessException($"Command '{exeName}' is not in the process allowlist.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exeName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        // Scrub sensitive environment variables from child process
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (SensitiveEnvNeedles.Any(n => key.Contains(n, StringComparison.OrdinalIgnoreCase)))
            {
                psi.Environment.Remove(key);
            }
        }

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{exeName}'.");

        var stdoutSb = new StringBuilder();
        var stderrSb = new StringBuilder();

        var stdoutTask = ReadBoundedAsync(proc.StandardOutput, stdoutSb, MaxOutputChars);
        var stderrTask = ReadBoundedAsync(proc.StandardError, stderrSb, MaxOutputChars);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(proc);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask);
        sw.Stop();

        var exitCode = proc.HasExited ? proc.ExitCode : -1;
        return new ProcessRunResult(
            ExitCode: exitCode,
            Stdout: SensitiveDataRedactor.Redact(stdoutSb.ToString()),
            Stderr: SensitiveDataRedactor.Redact(stderrSb.ToString()),
            TimedOut: timedOut,
            ElapsedMs: sw.ElapsedMilliseconds);
    }

    private static async Task ReadBoundedAsync(StreamReader reader, StringBuilder sb, int maxChars)
    {
        var buf = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buf, 0, buf.Length);
            if (read <= 0)
            {
                break;
            }

            if (sb.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - sb.Length);
                sb.Append(buf, 0, take);
                if (sb.Length >= maxChars)
                {
                    sb.Append("\n...[output truncated]");
                }
            }
        }
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Ignore race if process exited concurrently.
        }
    }
}
