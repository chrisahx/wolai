using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Wolai.Agent;

/// <summary>
/// Production <see cref="IProcessRunner"/>: starts the process with an argument array (no
/// shell interpolation) and a hard timeout. Command failures and timeouts are reported
/// through the result with ASCII notes instead of throwing.
/// </summary>
public sealed class SystemProcessRunner(ILogger<SystemProcessRunner> logger) : IProcessRunner
{
    public async Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var process = new Process { StartInfo = CreateStartInfo(fileName, arguments) };
            process.Start();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                return new ProcessRunResult(false, $"timed out after {(int)timeout.TotalSeconds} seconds");
            }
            return process.ExitCode == 0
                ? new ProcessRunResult(true, "exited with code 0")
                : new ProcessRunResult(false, $"exited with code {process.ExitCode}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Type-only discipline: the note stays ASCII and generic; the exception type is the
            // only detail logged.
            logger.LogWarning("Command {FileName} could not be started ({ExceptionType}).", fileName, exception.GetType().Name);
            return new ProcessRunResult(false, "command could not be started");
        }
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = fileName, UseShellExecute = false };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited on its own while being killed; nothing left to do.
        }
    }
}