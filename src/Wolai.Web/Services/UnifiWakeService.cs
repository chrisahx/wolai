using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Options;

namespace Wolai.Web.Services;

public sealed class UnifiWakeService : IUnifiWakeService, IDisposable
{
    private readonly UnifiOptions _options;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly CookieContainer _cookies = new();
    private string? _username;
    private string? _password;
    private bool _signedIn;
    private string? _csrfToken;

    public UnifiWakeService(IOptions<UnifiOptions> options)
    {
        _options = options.Value;

        if (!Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Unifi:BaseUrl must be an absolute HTTPS URL.");
        }

        if (string.IsNullOrWhiteSpace(_options.Site))
        {
            throw new InvalidOperationException("Configure Unifi:Site.");
        }

        // This service owns its handler so cookies stay private and survive between calls.
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AllowAutoRedirect = false
        };

        // Explicit opt-in, equivalent to curl --insecure, for this UniFi client only.
        if (_options.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;

        _client = new HttpClient(handler)
        {
            BaseAddress = baseUri,
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async Task WakeAsync(string macAddress, string username, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(macAddress)
            || !PhysicalAddress.TryParse(macAddress, out var address)
            || address.GetAddressBytes().Length != 6)
        {
            throw new ArgumentException("Provide a valid six-byte Ethernet MAC address.", nameof(macAddress));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        var mac = string.Join(":", address.GetAddressBytes().Select(value => value.ToString("x2")));

        // Serialize session use, including refresh, within this Blazor circuit.
        await _sessionLock.WaitAsync(cancellationToken);
        try
        {
            if (_username != username || _password != password)
            {
                _signedIn = false;
                _csrfToken = null;
                foreach (Cookie cookie in _cookies.GetAllCookies())
                    cookie.Expired = true;
                _username = username;
                _password = password;
            }

            if (!_signedIn)
                await SignInAsync(cancellationToken);

            using var response = await SendWakeAsync(mac, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // A stale session/CSRF token may cause either status. Retry only once.
                _signedIn = false;
                await SignInAsync(cancellationToken);
                using var retry = await SendWakeAsync(mac, cancellationToken);
                if (retry.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    _signedIn = false;

                retry.EnsureSuccessStatusCode();
                return;
            }

            response.EnsureSuccessStatusCode();
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        _signedIn = false;
        _csrfToken = null;

        using var response = await _client.PostAsJsonAsync("/api/auth/login", new
        {
            username = _username,
            password = _password
        }, cancellationToken);

        response.EnsureSuccessStatusCode();
        UpdateCsrfToken(response);
        _signedIn = true;
    }

    private async Task<HttpResponseMessage> SendWakeAsync(string mac, CancellationToken cancellationToken)
    {
        var site = Uri.EscapeDataString(_options.Site);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/proxy/network/v2/api/site/{site}/wake-on-lan/{mac}");

        if (!string.IsNullOrEmpty(_csrfToken))
            request.Headers.Add("X-CSRF-Token", _csrfToken);

        var response = await _client.SendAsync(request, cancellationToken);
        UpdateCsrfToken(response);
        return response;
    }

    private void UpdateCsrfToken(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("X-CSRF-Token", out var values))
            _csrfToken = values.FirstOrDefault();
    }

    public void Dispose()
    {
        _username = null;
        _password = null;
        _client.Dispose();
        _sessionLock.Dispose();
    }
}
