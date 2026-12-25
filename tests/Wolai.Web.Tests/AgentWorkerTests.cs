using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wolai.Agent;

namespace Wolai.Web.Tests;

/// <summary>
/// T007 agent lifetime tests (TC01-TC07 + added TC11-TC14): pair bootstrap with the 0600
/// token file, the poll/execute/ack loop over a fake HTTP server, fake process runner and
/// FakeTimeProvider. Mirrors the repo's HttpMessageHandler-fake unit convention.
/// </summary>
public sealed class AgentWorkerTests
{
    private static readonly Guid AgentId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private const string AgentToken = "agent-token-value";
    private const string PairingToken = "pairing-token-value";
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);

    /// <summary>T007-TC01 (AC1): the first run pairs once with the configured pairing token and
    /// persists {agentId, agentToken} to the token file (0600); a second run reuses the persisted
    /// token and never re-pairs.</summary>
    [Fact]
    public async Task FirstRunPairsOnceAndPersistsTokenFileAndSecondRunReusesIt()
    {
        var directory = CreateTempDirectory();
        try
        {
            var tokenFile = Path.Combine(directory, "agent-token.json");
            var server = new FakeServer(request =>
                request.Method == HttpMethod.Post
                    ? Task.FromResult(Json(HttpStatusCode.OK, $$"""{"agentId":"{{AgentId}}","agentToken":"{{AgentToken}}"}"""))
                    : Task.FromResult(Json(HttpStatusCode.OK, "[]")));
            var options = new AgentOptions
            {
                ServerUrl = "https://wolai.test",
                PairingToken = PairingToken,
                TokenFilePath = tokenFile
            };

            // First run: pairs, persists, then polls until cancelled.
            using var firstRunCancellation = new CancellationTokenSource();
            var firstRun = CreateWorker(options, server, new FakeProcessRunner(), new FakeTimeProvider(),
                new CollectingLogger()).RunAsync(firstRunCancellation.Token);
            await WaitUntilAsync(() => server.Requests.Count >= 2 && File.Exists(tokenFile));
            firstRunCancellation.Cancel();
            Assert.Equal(0, await firstRun);

            var pair = Assert.Single(server.Requests, request => request.Uri.AbsolutePath == "/agents/pair");
            Assert.Equal(HttpMethod.Post, pair.Method);
            Assert.Null(pair.Authorization);
            Assert.Contains(PairingToken, pair.Body);

            // The token file carries the pair result and owner-only permissions.
            var saved = File.ReadAllText(tokenFile);
            Assert.Contains(AgentId.ToString(), saved);
            Assert.Contains(AgentToken, saved);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(tokenFile));

            // Second run with the same token file: no pairing, polling uses the persisted credentials.
            server.Requests.Clear();
            using var secondRunCancellation = new CancellationTokenSource();
            var secondRun = CreateWorker(options, server, new FakeProcessRunner(), new FakeTimeProvider(),
                new CollectingLogger()).RunAsync(secondRunCancellation.Token);
            await WaitUntilAsync(() => server.Requests.Count >= 1);
            secondRunCancellation.Cancel();
            Assert.Equal(0, await secondRun);

            Assert.DoesNotContain(server.Requests, request => request.Uri.AbsolutePath == "/agents/pair");
            var poll = Assert.Single(server.Requests);
            Assert.Equal(HttpMethod.Get, poll.Method);
            Assert.Equal($"/agents/{AgentId}/commands", poll.Uri.AbsolutePath);
            Assert.Equal($"Bearer {AgentToken}", poll.Authorization);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>T007-TC02 (AC2): with no persisted token file and no pairing token the agent
    /// fails startup with a clear error and a non-zero exit code without making any HTTP call.</summary>
    [Fact]
    public async Task RunWithoutTokenOrPairingTokenFailsWithoutPolling()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new AgentOptions
            {
                ServerUrl = "https://wolai.test",
                TokenFilePath = Path.Combine(directory, "missing-token.json")
            };
            var server = new FakeServer(_ => Task.FromResult(Json(HttpStatusCode.OK, "[]")));
            var logger = new CollectingLogger();
            var worker = CreateWorker(options, server, new FakeProcessRunner(), new FakeTimeProvider(), logger);

            var exitCode = await worker.RunAsync(CancellationToken.None);

            Assert.NotEqual(0, exitCode);
            Assert.Empty(server.Requests);
            Assert.Contains(logger.Entries, entry =>
                entry.Level == LogLevel.Error && entry.Message.Contains("PairingToken", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>T007-TC03 (AC3): the poll loop GETs /agents/{agentId}/commands with the bearer
    /// header on each tick; a delivered poweroff command runs exactly sudo -n systemctl poweroff
    /// (argument array, no shell) and the result is acked as success.</summary>
    [Fact]
    public async Task PollDeliversPoweroffCommandWhichIsExecutedAndAcked()
    {
        using var harness = new WorkerHarness();
        var commandId = Guid.NewGuid();
        var polls = 0;
        var server = new FakeServer(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var nth = Interlocked.Increment(ref polls);
                var body = nth == 1
                    ? "[]"
                    : $$"""[{"id":"{{commandId}}","type":"poweroff","issuedAt":"2026-12-25T10:00:00Z","expiresAt":"2026-12-25T10:05:00Z"}]""";
                return Task.FromResult(Json(HttpStatusCode.OK, body));
            }
            return Task.FromResult(Json(HttpStatusCode.OK, """{"status":"completed"}"""));
        });
        var runner = new FakeProcessRunner();
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, runner, cancellation.Token);

        // First poll happens immediately with the persisted bearer credentials.
        await WaitUntilAsync(() => server.Requests.Count >= 1);
        var firstPoll = server.Requests.First(request => request.Method == HttpMethod.Get);
        Assert.Equal($"/agents/{AgentId}/commands", firstPoll.Uri.AbsolutePath);
        Assert.Equal($"Bearer {AgentToken}", firstPoll.Authorization);

        // One interval later the delivered command is executed and acked.
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => runner.Calls.Count >= 1);
        await WaitUntilAsync(() => server.Requests.Any(request => request.Method == HttpMethod.Post));

        var call = Assert.Single(runner.Calls);
        Assert.Equal("sudo", call.FileName);
        Assert.Equal(["-n", "systemctl", "poweroff"], call.Arguments);
        Assert.Equal(ProcessTimeout, call.Timeout);

        var ack = Assert.Single(server.Requests, request => request.Method == HttpMethod.Post);
        Assert.Equal($"/agents/{AgentId}/commands/{commandId}/result", ack.Uri.AbsolutePath);
        Assert.Equal($"Bearer {AgentToken}", ack.Authorization);
        Assert.Contains("\"success\":true", ack.Body);
        Assert.Contains("exited with code 0", ack.Body);

        cancellation.Cancel();
        Assert.Equal(0, await run);
    }

    /// <summary>T007-TC04 (AC4): a command with an unknown type is never executed and is acked
    /// as a failure noting the unsupported type.</summary>
    [Fact]
    public async Task UnknownCommandTypeIsNeverExecutedAndAckedUnsupported()
    {
        using var harness = new WorkerHarness();
        var server = new FakeServer(request =>
            request.Method == HttpMethod.Get
                ? Task.FromResult(Json(HttpStatusCode.OK,
                    """[{"id":"66666666-7777-8888-9999-aaaaaaaaaaaa","type":"reboot-xyz","issuedAt":"2026-12-25T10:00:00Z","expiresAt":"2026-12-25T10:05:00Z"}]"""))
                : Task.FromResult(Json(HttpStatusCode.OK, """{"status":"completed"}""")));
        var runner = new FakeProcessRunner();
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, runner, cancellation.Token);

        await WaitUntilAsync(() => server.Requests.Any(request => request.Method == HttpMethod.Post));

        Assert.Empty(runner.Calls);
        var ack = Assert.Single(server.Requests, request => request.Method == HttpMethod.Post);
        Assert.Contains("\"success\":false", ack.Body);
        Assert.Contains("unsupported", ack.Body);

        cancellation.Cancel();
        Assert.Equal(0, await run);
    }

    /// <summary>T007-TC05 (AC5): a failing poweroff command (non-zero exit) is acked as a failure
    /// with its note and the loop keeps polling on the next tick.</summary>
    [Fact]
    public async Task ProcessFailureIsAckedAndTheLoopContinues()
    {
        using var harness = new WorkerHarness();
        var polls = 0;
        var server = new FakeServer(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var nth = Interlocked.Increment(ref polls);
                var body = nth == 1
                    ? "[]"
                    : """[{"id":"66666666-7777-8888-9999-aaaaaaaaaaaa","type":"poweroff","issuedAt":"2026-12-25T10:00:00Z","expiresAt":"2026-12-25T10:05:00Z"}]""";
                return Task.FromResult(Json(HttpStatusCode.OK, body));
            }
            return Task.FromResult(Json(HttpStatusCode.OK, """{"status":"completed"}"""));
        });
        var runner = new FakeProcessRunner { NextResult = () => new(false, "exited with code 1") };
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, runner, cancellation.Token);

        // The first tick finds an empty queue; the next tick delivers the failing command.
        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 1);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => server.Requests.Any(request => request.Method == HttpMethod.Post));
        var ack = Assert.Single(server.Requests, request => request.Method == HttpMethod.Post);
        Assert.Contains("\"success\":false", ack.Body);
        Assert.Contains("exited with code 1", ack.Body);

        // The failed command does not stop the loop: the next tick polls again.
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 3);
        Assert.False(run.IsCompleted);

        cancellation.Cancel();
        Assert.Equal(0, await run);
    }

    /// <summary>T007-TC06 (AC6): a network error or a 5xx on poll is logged (type/status only)
    /// and the loop continues on the next tick; no exception escapes.</summary>
    [Theory]
    [InlineData(true)]  // HttpRequestException
    [InlineData(false)] // HTTP 500
    public async Task PollTransientFailureIsLoggedAndTheLoopContinues(bool throwNetworkError)
    {
        using var harness = new WorkerHarness();
        var polls = 0;
        var server = new FakeServer(request =>
        {
            if (request.Method != HttpMethod.Get)
                return Task.FromResult(Json(HttpStatusCode.OK, "[]"));
            var nth = Interlocked.Increment(ref polls);
            if (nth == 1)
            {
                if (throwNetworkError)
                    throw new HttpRequestException("connection refused");
                return Task.FromResult(Json(HttpStatusCode.InternalServerError, """{"error":"boom"}"""));
            }
            return Task.FromResult(Json(HttpStatusCode.OK, "[]"));
        });
        var logger = new CollectingLogger();
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, new FakeProcessRunner(), cancellation.Token, logger);

        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 1);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 2);

        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("poll", StringComparison.OrdinalIgnoreCase));
        Assert.False(run.IsCompleted);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains(AgentToken, StringComparison.Ordinal));

        cancellation.Cancel();
        Assert.Equal(0, await run);
    }

    /// <summary>T007-TC07 (AC7): a 401 on poll logs a clear credential-revocation error, stops
    /// polling after the single request and reaches the non-zero exit path.</summary>
    [Fact]
    public async Task PollUnauthorizedStopsLoopWithNonZeroExit()
    {
        using var harness = new WorkerHarness();
        var server = new FakeServer(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized, """{"error":"Missing or invalid agent credentials."}""")));
        var logger = new CollectingLogger();
        var worker = CreateWorker(harness.Options, server, new FakeProcessRunner(), harness.Clock, logger);

        var exitCode = await worker.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exitCode);
        var poll = Assert.Single(server.Requests);
        Assert.Equal(HttpMethod.Get, poll.Method);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("credential", StringComparison.OrdinalIgnoreCase));
        // The run completed on its own: no further polls are possible or scheduled.
        await Task.Delay(50);
        Assert.Single(server.Requests);
    }

    /// <summary>T007-TC11 (added, AC2 boundary): a missing, relative or non-HTTPS ServerUrl fails
    /// startup with a clear error before any HTTP call, even when a pairing token is configured.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not-a-url")]
    [InlineData("http://wolai.test")]
    public async Task InvalidServerUrlFailsWithoutPolling(string serverUrl)
    {
        using var harness = new WorkerHarness();
        var options = new AgentOptions
        {
            ServerUrl = serverUrl,
            PairingToken = PairingToken,
            TokenFilePath = harness.TokenFile
        };
        var server = new FakeServer(_ => Task.FromResult(Json(HttpStatusCode.OK, "[]")));
        var logger = new CollectingLogger();
        var worker = CreateWorker(options, server, new FakeProcessRunner(), harness.Clock, logger);

        var exitCode = await worker.RunAsync(CancellationToken.None);

        Assert.NotEqual(0, exitCode);
        Assert.Empty(server.Requests);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Error && entry.Message.Contains("ServerUrl", StringComparison.Ordinal));
    }

    /// <summary>T007-TC12 (added, AC1 boundary): a corrupt token file is logged as unreadable and
    /// replaced by a fresh successful pair instead of crashing the agent.</summary>
    [Fact]
    public async Task CorruptTokenFileFallsBackToPairing()
    {
        using var harness = new WorkerHarness();
        await File.WriteAllTextAsync(harness.TokenFile, "{ this is not json");
        var server = new FakeServer(request =>
            request.Method == HttpMethod.Post
                ? Task.FromResult(Json(HttpStatusCode.OK, $$"""{"agentId":"{{AgentId}}","agentToken":"{{AgentToken}}"}"""))
                : Task.FromResult(Json(HttpStatusCode.OK, "[]")));
        var logger = new CollectingLogger();
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, new FakeProcessRunner(), cancellation.Token, logger,
            options => options.PairingToken = PairingToken);

        await WaitUntilAsync(() => server.Requests.Any(request => request.Uri.AbsolutePath == "/agents/pair"));
        cancellation.Cancel();
        Assert.Equal(0, await run);

        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("token file", StringComparison.OrdinalIgnoreCase));
        var saved = await File.ReadAllTextAsync(harness.TokenFile);
        Assert.Contains(AgentToken, saved);
    }

    /// <summary>T007-TC13 (added, D008 best-effort ack carry-forward): a rejected ack (404 for an
    /// unknown/expired command) is not retried and does not stop the loop; the next tick still polls.</summary>
    [Fact]
    public async Task AckRejectionIsBestEffortAndTheLoopContinues()
    {
        using var harness = new WorkerHarness();
        var polls = 0;
        var server = new FakeServer(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var nth = Interlocked.Increment(ref polls);
                var body = nth == 1
                    ? "[]"
                    : """[{"id":"66666666-7777-8888-9999-aaaaaaaaaaaa","type":"poweroff","issuedAt":"2026-12-25T10:00:00Z","expiresAt":"2026-12-25T10:05:00Z"}]""";
                return Task.FromResult(Json(HttpStatusCode.OK, body));
            }
            // Every ack is rejected, e.g. the command expired before the ack arrived.
            return Task.FromResult(Json(HttpStatusCode.NotFound, """{"error":"Unknown, expired or foreign command for this agent."}"""));
        });
        var runner = new FakeProcessRunner();
        var logger = new CollectingLogger();
        using var cancellation = new CancellationTokenSource();
        var run = harness.StartWorker(server, runner, cancellation.Token, logger);

        // The first tick finds an empty queue; the next tick delivers a command whose ack is
        // rejected (e.g. the command expired before the ack arrived).
        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 1);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => server.Requests.Any(request => request.Method == HttpMethod.Post));
        // Best effort: exactly one ack attempt, no retry storm.
        Assert.Single(server.Requests, request => request.Method == HttpMethod.Post);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("ack", StringComparison.OrdinalIgnoreCase));

        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await WaitUntilAsync(() => Volatile.Read(ref polls) >= 3);
        Assert.False(run.IsCompleted);

        cancellation.Cancel();
        Assert.Equal(0, await run);
    }

    /// <summary>T007-TC14 (added, AC8-adjacent): the configured MachineName labels log messages.</summary>
    [Fact]
    public async Task MachineNameLabelsLogMessages()
    {
        var directory = CreateTempDirectory();
        try
        {
            var options = new AgentOptions
            {
                ServerUrl = "https://wolai.test",
                TokenFilePath = Path.Combine(directory, "missing-token.json"),
                MachineName = "lab-1"
            };
            var server = new FakeServer(_ => Task.FromResult(Json(HttpStatusCode.OK, "[]")));
            var logger = new CollectingLogger();
            var worker = CreateWorker(options, server, new FakeProcessRunner(), new FakeTimeProvider(), logger);

            var exitCode = await worker.RunAsync(CancellationToken.None);

            Assert.NotEqual(0, exitCode);
            Assert.Contains(logger.Entries, entry => entry.Message.Contains("[lab-1]", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "wolai-agent-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static AgentWorker CreateWorker(AgentOptions options, HttpMessageHandler handler,
        IProcessRunner runner, TimeProvider timeProvider, ILogger<AgentWorker> logger)
    {
        var client = new HttpClient(handler);
        if (Uri.TryCreate(options.ServerUrl, UriKind.Absolute, out var baseUri))
            client.BaseAddress = baseUri;
        return new AgentWorker(Options.Create(options), new AgentTokenStore(options.TokenFilePath),
            new AgentApiClient(client), runner, timeProvider, logger);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The expected condition was not observed within 5 seconds.");
            await Task.Delay(10);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body);

    /// <summary>Records every request (method, URI, bearer header, body) and delegates the
    /// response to the test's responder; cancellation is ignored so shutdown stays deterministic.</summary>
    private sealed class FakeServer(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public ConcurrentQueue<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(CancellationToken.None);
            Requests.Enqueue(new CapturedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return await handler(request);
        }
    }

    private sealed class CollectingLogger : ILogger<AgentWorker>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Calls { get; } = [];

        public Func<ProcessRunResult> NextResult { get; set; } = () => new(true, "exited with code 0");

        public Task<ProcessRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments, timeout));
            return Task.FromResult(NextResult());
        }
    }

    /// <summary>A worker harness with a pre-seeded token file, a fake clock and options the
    /// individual test can adjust before starting the worker.</summary>
    private sealed class WorkerHarness : IDisposable
    {
        private readonly string _directory = CreateTempDirectory();

        public FakeTimeProvider Clock { get; } = new();

        public string TokenFile => Path.Combine(_directory, "agent-token.json");

        public AgentOptions Options { get; }

        public WorkerHarness()
        {
            Options = new AgentOptions
            {
                ServerUrl = "https://wolai.test",
                TokenFilePath = TokenFile
            };
            new AgentTokenStore(TokenFile).Save(new AgentIdentity(AgentId, AgentToken));
        }

        public Task<int> StartWorker(FakeServer server, IProcessRunner runner, CancellationToken cancellationToken,
            ILogger<AgentWorker>? logger = null, Action<AgentOptions>? configure = null)
        {
            configure?.Invoke(Options);
            return CreateWorker(Options, server, runner, Clock, logger ?? new CollectingLogger())
                .RunAsync(cancellationToken);
        }

        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }
}