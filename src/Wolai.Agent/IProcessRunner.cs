namespace Wolai.Agent;

/// <summary>
/// Seam for running external commands so tests observe the exact invocation without
/// executing it. Implementations report failures through the result instead of throwing.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a command run: whether it succeeded and a short note for the ack.</summary>
public sealed record ProcessRunResult(bool Success, string Note);