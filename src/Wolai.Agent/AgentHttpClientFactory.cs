namespace Wolai.Agent;

/// <summary>
/// Builds the agent's HTTP message handler. Server certificate validation is strict by
/// default; AllowUntrustedCertificate (D005) is an explicit opt-in that accepts any server
/// certificate, mirroring the UnifiWakeService semantics and reducing server authentication.
/// </summary>
public static class AgentHttpClientFactory
{
    public static HttpMessageHandler CreateHandler(AgentOptions options)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        if (options.AllowUntrustedCertificate)
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        return handler;
    }
}