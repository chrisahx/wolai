using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

internal sealed class TestDatabase : IAsyncDisposable
{
    private readonly SqliteConnection? _sqlite;
    private readonly string? _adminConnection;
    private readonly string _name = "wolai_tests_" + Guid.NewGuid().ToString("N");
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "wolai-keys-" + Guid.NewGuid());
    public IDataProtectionProvider Protection { get; }
    public DbContextOptions<WolaiDbContext> Options { get; }

    public TestDatabase()
    {
        Protection = DataProtectionProvider.Create(new DirectoryInfo(_keys), b => b.SetApplicationName("Wolai.Tests"));
        var builder = new DbContextOptionsBuilder<WolaiDbContext>();
        _adminConnection = Environment.GetEnvironmentVariable("WOLAI_TEST_POSTGRES");
        if (string.IsNullOrEmpty(_adminConnection))
        {
            _sqlite = new SqliteConnection("Data Source=:memory:");
            _sqlite.Open();
            builder.UseSqlite(_sqlite);
        }
        else
        {
            using var admin = new NpgsqlConnection(_adminConnection);
            admin.Open();
            using var command = new NpgsqlCommand($"CREATE DATABASE {_name}", admin);
            command.ExecuteNonQuery();
            var connection = new NpgsqlConnectionStringBuilder(_adminConnection) { Database = _name };
            builder.UseNpgsql(connection.ConnectionString);
        }
        Options = builder.Options;
        using var db = Create();
        if (_sqlite is not null) db.Database.EnsureCreated();
        else db.Database.Migrate();
    }

    public WolaiDbContext Create() => new(Options, Protection);
    public WolaiDbContext CreateWithReloadedKeys() => new(Options,
        DataProtectionProvider.Create(new DirectoryInfo(_keys), b => b.SetApplicationName("Wolai.Tests")));
    public void Register(IServiceCollection services)
    {
        services.AddSingleton(Protection);
        services.AddScoped(_ => Create());
    }

    public static Machine Machine() => new()
    {
        Name = "workstation", IpAddress = "127.0.0.1", MacAddress = "00:11:22:33:44:55"
    };

    public static InferenceProvider Provider(Machine machine, string name = "llama.cpp", string? token = null)
    {
        var provider = new InferenceProvider
        {
            Machine = machine, Name = name, Type = name, Port = 8080,
            AuthenticationType = token is null ? ProviderAuthenticationType.None : ProviderAuthenticationType.Bearer,
            BearerToken = token
        };
        machine.Providers.Add(provider);
        return provider;
    }

    public async ValueTask DisposeAsync()
    {
        if (_sqlite is not null) await _sqlite.DisposeAsync();
        else
        {
            await using var db = Create();
            await db.Database.EnsureDeletedAsync();
        }
        if (Directory.Exists(_keys)) Directory.Delete(_keys, true);
    }
}
