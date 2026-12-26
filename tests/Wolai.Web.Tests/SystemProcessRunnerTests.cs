using Microsoft.Extensions.Logging.Abstractions;
using Wolai.Agent;

namespace Wolai.Web.Tests;

/// <summary>
/// T007-TC15 (added): the production process runner against real processes — success,
/// non-zero exit, timeout kill and start failure are reported through the result without
/// throwing. Unix-only; the runner targets the Linux sudo/systemctl deployment.
/// </summary>
public sealed class SystemProcessRunnerTests
{
    private static readonly SystemProcessRunner Runner = new(NullLogger<SystemProcessRunner>.Instance);

    [Fact]
    public async Task SuccessfulProcessReportsSuccess()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await Runner.RunAsync("/bin/true", [], TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
    }

    [Fact]
    public async Task NonZeroExitReportsFailureWithTheExitCode()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await Runner.RunAsync("/bin/false", [], TimeSpan.FromSeconds(5));

        Assert.False(result.Success);
        Assert.Contains("exited with code 1", result.Note);
    }

    [Fact]
    public async Task TimeoutKillsTheProcessAndReportsFailure()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await Runner.RunAsync("/bin/sleep", ["5"], TimeSpan.FromMilliseconds(200));

        Assert.False(result.Success);
        Assert.Contains("timed out", result.Note);
    }

    [Fact]
    public async Task StartFailureReportsFailureWithoutThrowing()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await Runner.RunAsync("/definitely/not/a/binary", [], TimeSpan.FromSeconds(5));

        Assert.False(result.Success);
        Assert.Equal("command could not be started", result.Note);
    }
}