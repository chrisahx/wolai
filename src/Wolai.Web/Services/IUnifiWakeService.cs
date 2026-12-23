namespace Wolai.Web.Services;

public interface IUnifiWakeService
{
    Task WakeAsync(string macAddress, string username, string password, CancellationToken cancellationToken = default);
}
