namespace Wolai.Web.Services;

public sealed class UnifiOptions
{
    public string BaseUrl { get; set; } = "";
    public string Site { get; set; } = "default";
    public bool AllowUntrustedCertificate { get; set; }
}
