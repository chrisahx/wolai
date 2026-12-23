using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Services;

public sealed class MachineHealthService(HttpClient client)
{
    public async Task<bool> IsHealthyAsync(HealthCheck check, CancellationToken cancellationToken = default, string? bearerToken = null)
    {
        Validator.ValidateObject(check, new ValidationContext(check), validateAllProperties: true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (check.Type == HealthCheckType.Ping)
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(IPAddress.Parse(check.Target),
                    TimeSpan.FromSeconds(5), cancellationToken: timeout.Token);
                return reply.Status == IPStatus.Success;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, check.Target);
            if (bearerToken is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (PingException)
        {
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
