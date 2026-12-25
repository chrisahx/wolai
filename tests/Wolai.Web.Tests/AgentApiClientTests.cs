using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Wolai.Agent;

namespace Wolai.Web.Tests;

/// <summary>
/// T007 agent HTTP client contract tests (pair/poll/ack shapes and error classification
/// supporting TC01/TC03-TC07) and T007-TC08 (AC8): strict certificate validation by
/// default; AllowUntrustedCertificate is the single documented opt-out (D005).
/// </summary>
public sealed class AgentApiClientTests
{
    private static readonly Guid AgentId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static AgentIdentity Identity => new(AgentId, "agent-token");

    [Fact]
    public async Task PairPostsThePairingTokenAndParsesTheIdentityResponse()
    {
        using var client = CreateClient(_ => Task.FromResult(Json(HttpStatusCode.OK,
            $$"""{"agentId":"{{AgentId}}","agentToken":"fresh-token"}""")), out var requests);

        var pair = await new AgentApiClient(client).PairAsync("pairing-value");

        Assert.NotNull(pair);
        Assert.Equal(AgentId, pair.AgentId);
        Assert.Equal("fresh-token", pair.AgentToken);
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/agents/pair", request.Uri.AbsolutePath);
        Assert.Null(request.Authorization);
        Assert.Contains("pairing-value", request.Body);
    }

    [Fact]
    public async Task PairReturnsNullWhenTheServerRejectsTheToken()
    {
        using var client = CreateClient(_ => Task.FromResult(Json(HttpStatusCode.Unauthorized,
            """{"error":"Invalid, expired or already-used pairing token."}""")), out _);

        Assert.Null(await new AgentApiClient(client).PairAsync("bad-token"));
    }

    [Fact]
    public async Task PollSendsTheBearerHeaderAndParsesTheCommandDto()
    {
        using var client = CreateClient(_ => Task.FromResult(Json(HttpStatusCode.OK,
            $$"""[{"id":"{{Guid.NewGuid()}}","type":"poweroff","issuedAt":"2026-12-25T10:00:00Z","expiresAt":"2026-12-25T10:05:00Z"}]""")),
            out var requests);

        var result = await new AgentApiClient(client).PollAsync(Identity);

        Assert.Equal(PollStatus.Success, result.Status);
        var command = Assert.Single(result.Commands);
        Assert.Equal("poweroff", command.Type);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), command.IssuedAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 5, 0, TimeSpan.Zero), command.ExpiresAt);
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"/agents/{AgentId}/commands", request.Uri.AbsolutePath);
        Assert.Equal("Bearer agent-token", request.Authorization);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task PollClassifiesAuthorizationFailuresAsUnauthorized(int statusCode)
    {
        using var client = CreateClient(_ => Task.FromResult(Json((HttpStatusCode)statusCode,
            """{"error":"Missing or invalid agent credentials."}""")), out _);

        var result = await new AgentApiClient(client).PollAsync(Identity);

        Assert.Equal(PollStatus.Unauthorized, result.Status);
    }

    [Theory]
    [InlineData(true)]  // network failure
    [InlineData(false)] // HTTP 500
    public async Task PollClassifiesNetworkAndServerErrorAsTransient(bool throwNetworkError)
    {
        using var client = CreateClient(_ =>
        {
            if (throwNetworkError)
                throw new HttpRequestException("connection refused");
            return Task.FromResult(Json(HttpStatusCode.InternalServerError, """{"error":"boom"}"""));
        }, out _);

        var result = await new AgentApiClient(client).PollAsync(Identity);

        Assert.Equal(PollStatus.TransientError, result.Status);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(400, false)] // malformed body rejection
    [InlineData(404, false)] // unknown/foreign/expired command
    [InlineData(401, false)] // revoked between poll and ack
    public async Task AckTreatsAnyNonSuccessAsBestEffortFailure(int statusCode, bool expected)
    {
        using var client = CreateClient(_ => Task.FromResult(Json((HttpStatusCode)statusCode, "{}")), out var requests);

        var acked = await new AgentApiClient(client).AckAsync(Identity, Guid.NewGuid(), true, "note");

        Assert.Equal(expected, acked);
        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Contains("\"success\":true", request.Body);
        Assert.Contains("\"note\":\"note\"", request.Body);
    }

    [Fact]
    public async Task AckReturnsFalseOnNetworkFailure()
    {
        using var client = CreateClient(_ => throw new HttpRequestException("connection refused"), out _);

        Assert.False(await new AgentApiClient(client).AckAsync(Identity, Guid.NewGuid(), true, "note"));
    }

    /// <summary>T007-TC08 (AC8): the handler validates server certificates strictly by default
    /// and only skips validation when AllowUntrustedCertificate is explicitly set.</summary>
    [Fact]
    public void CertificateValidationIsStrictByDefaultAndSkippedOnlyWhenOptedIn()
    {
        var strict = Assert.IsType<HttpClientHandler>(AgentHttpClientFactory.CreateHandler(new AgentOptions()));
        Assert.Null(strict.ServerCertificateCustomValidationCallback);

        var optedIn = Assert.IsType<HttpClientHandler>(
            AgentHttpClientFactory.CreateHandler(new AgentOptions { AllowUntrustedCertificate = true }));
        var callback = optedIn.ServerCertificateCustomValidationCallback;
        Assert.NotNull(callback);
        Assert.True(callback(new HttpRequestMessage(), null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
    }

    private static HttpClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler,
        out List<CapturedRequest> requests)
    {
        var recorded = new List<CapturedRequest>();
        requests = recorded;
        return new HttpClient(new RecordingHandler(handler, recorded)) { BaseAddress = new Uri("https://wolai.test") };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body);

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler, List<CapturedRequest> requests) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(CancellationToken.None);
            requests.Add(new CapturedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            return await handler(request);
        }
    }
}