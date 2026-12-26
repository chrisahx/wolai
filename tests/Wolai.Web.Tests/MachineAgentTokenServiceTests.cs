using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Data;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T002-TC01..TC07 (+ added TC13/TC14): the MachineAgentTokenService credential lifecycle —
/// one-time pairing generation (encrypted at rest, superseding, expiring), single-use pairing
/// into an agent token, machine-scoped FixedTimeEquals validation and revocation. Unit level
/// over TestDatabase, mirroring MachineAgentPersistenceTests.
/// </summary>
public sealed class MachineAgentTokenServiceTests
{
    /// <summary>T002-TC01 (AC1): generation returns the plaintext once, stores it encrypted with
    /// an expiry, and a second generation supersedes the first (the superseded token is rejected).</summary>
    [Fact]
    public async Task GeneratePairingTokenReturnsPlaintextOnceStoresEncryptedAndSupersedesPrevious()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);

        var first = await service.GeneratePairingTokenAsync(machine.Id);
        Assert.NotEmpty(first);
        var firstCiphertext = await ReadPairingCiphertextAsync(db);
        Assert.DoesNotContain(first, firstCiphertext);

        var second = await service.GeneratePairingTokenAsync(machine.Id);
        Assert.NotEmpty(second);
        Assert.NotEqual(first, second);
        var secondCiphertext = await ReadPairingCiphertextAsync(db);
        Assert.DoesNotContain(second, secondCiphertext);
        // Supersede at rest: the stored pairing token is the second generation, not the first.
        Assert.NotEqual(firstCiphertext, secondCiphertext);

        // The expiry comes from the options TTL (D006 default 15 minutes). SQLite round-trips
        // DateTime without Kind, so the UTC discipline is asserted via the UTC tick range.
        var expiresAt = (await db.Machines.AsNoTracking().SingleAsync()).AgentPairingTokenExpiresAt;
        Assert.NotNull(expiresAt);
        var now = DateTime.UtcNow;
        Assert.InRange(expiresAt.Value, now.AddMinutes(14), now.AddMinutes(16));

        // The superseded first token no longer pairs (see T002-TC14 for the dedicated case).
        Assert.Null(await service.PairAsync(first));
    }

    /// <summary>T002-TC02 (AC2): a valid unexpired pairing token exchanges for the machine's agent
    /// token; the pairing token is consumed (stored null) and the agent token is stored encrypted.</summary>
    [Fact]
    public async Task PairAsyncValidTokenIssuesAgentTokenAndConsumesPairingToken()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);
        var pairingToken = await service.GeneratePairingTokenAsync(machine.Id);

        var result = await service.PairAsync(pairingToken);
        Assert.NotNull(result);
        Assert.Equal(machine.Id, result.AgentId);
        Assert.False(string.IsNullOrWhiteSpace(result.AgentToken));

        // Single use: the pairing token is consumed on success.
        var saved = await db.Machines.AsNoTracking().SingleAsync();
        Assert.Null(saved.AgentPairingToken);
        Assert.Null(saved.AgentPairingTokenExpiresAt);
        Assert.NotNull(saved.AgentTokenIssuedAt);

        // The agent token is stored encrypted, never plaintext.
        var ciphertext = await ReadAgentCiphertextAsync(db);
        Assert.NotEmpty(ciphertext);
        Assert.DoesNotContain(result.AgentToken, ciphertext);
    }

    /// <summary>T002-TC03 (AC2): reusing a consumed pairing token fails and issues nothing new.</summary>
    [Fact]
    public async Task PairAsyncReuseOfConsumedTokenFails()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);
        var pairingToken = await service.GeneratePairingTokenAsync(machine.Id);
        var first = await service.PairAsync(pairingToken);
        Assert.NotNull(first);

        var second = await service.PairAsync(pairingToken);
        Assert.Null(second);
        // The reuse issued no new agent token; the first pair's token is unchanged.
        var saved = await db.Machines.AsNoTracking().SingleAsync();
        Assert.Equal(first.AgentToken, saved.AgentToken);
    }

    /// <summary>T002-TC04 (AC2): an expired pairing token is rejected and issues nothing.</summary>
    [Fact]
    public async Task PairAsyncExpiredTokenFails()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var clock = new FakeTimeProvider();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), clock);
        var pairingToken = await service.GeneratePairingTokenAsync(machine.Id);

        // Advance to exactly the D006 default expiry boundary (15 minutes).
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Null(await service.PairAsync(pairingToken));
        var saved = await db.Machines.AsNoTracking().SingleAsync();
        Assert.Null(saved.AgentToken);
        Assert.Null(saved.AgentTokenIssuedAt);
    }

    /// <summary>T002-TC05 (AC2): an unknown pairing token fails with no state change.</summary>
    [Fact]
    public async Task PairAsyncUnknownTokenFailsWithoutStateChange()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);

        Assert.Null(await service.PairAsync(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.Null(await service.PairAsync(""));
        Assert.Null(await service.PairAsync(null));

        var saved = await db.Machines.AsNoTracking().SingleAsync();
        Assert.Null(saved.AgentToken);
        Assert.Null(saved.AgentPairingToken);
    }

    /// <summary>T002-TC06 (AC3): validation accepts the exact issued token for its machine and
    /// rejects wrong, cross-machine and revoked tokens.</summary>
    [Fact]
    public async Task ValidateAgentTokenIsMachineScopedAndRejectsWrongAndRevoked()
    {
        await using var store = new TestDatabase();
        var machineA = TestDatabase.Machine();
        machineA.Name = "machine-a";
        var machineB = TestDatabase.Machine();
        machineB.Name = "machine-b";
        await using (var seed = store.Create())
        {
            seed.Machines.AddRange(machineA, machineB);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);
        var pairedA = await service.PairAsync(await service.GeneratePairingTokenAsync(machineA.Id));
        var pairedB = await service.PairAsync(await service.GeneratePairingTokenAsync(machineB.Id));
        Assert.NotNull(pairedA);
        Assert.NotNull(pairedB);

        Assert.True(await service.ValidateAgentTokenAsync(machineA.Id, pairedA.AgentToken));
        // Cross-machine: machine B's token is not machine A's credential.
        Assert.False(await service.ValidateAgentTokenAsync(machineA.Id, pairedB.AgentToken));
        Assert.False(await service.ValidateAgentTokenAsync(machineA.Id, "wrong-token"));
        Assert.False(await service.ValidateAgentTokenAsync(machineA.Id, null));

        // After revoke, the issued token no longer validates.
        await service.RevokeAgentAsync(machineA.Id);
        Assert.False(await service.ValidateAgentTokenAsync(machineA.Id, pairedA.AgentToken));
    }

    /// <summary>T002-TC07 (AC4): revocation clears agent + pairing tokens; validation and pairing
    /// with old credentials fail until a new pairing token is generated.</summary>
    [Fact]
    public async Task RevokeAgentClearsTokensAndBlocksOldCredentials()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);

        // Precondition: the machine has both an agent token and a pairing token.
        var paired = await service.PairAsync(await service.GeneratePairingTokenAsync(machine.Id));
        Assert.NotNull(paired);
        var pairingToken = await service.GeneratePairingTokenAsync(machine.Id);
        Assert.NotNull((await db.Machines.AsNoTracking().SingleAsync()).AgentPairingToken);

        await service.RevokeAgentAsync(machine.Id);

        var saved = await db.Machines.AsNoTracking().SingleAsync();
        Assert.Null(saved.AgentToken);
        Assert.Null(saved.AgentTokenIssuedAt);
        Assert.Null(saved.AgentPairingToken);
        Assert.Null(saved.AgentPairingTokenExpiresAt);
        Assert.False(await service.ValidateAgentTokenAsync(machine.Id, paired.AgentToken));
        Assert.Null(await service.PairAsync(pairingToken));

        // A fresh pairing token re-enables pairing.
        var repaired = await service.PairAsync(await service.GeneratePairingTokenAsync(machine.Id));
        Assert.NotNull(repaired);
        Assert.True(await service.ValidateAgentTokenAsync(machine.Id, repaired.AgentToken));
    }

    /// <summary>T002-TC13 (added, D006): the Agent options defaults and section binding; unset
    /// values keep the D006 defaults and the section is optional.</summary>
    [Fact]
    public void AgentOptionsDefaultsMatchD006()
    {
        var options = new AgentOptions();
        Assert.Equal(10, options.PollIntervalSeconds);
        Assert.Equal(3, options.MissThreshold);
        Assert.Equal(300, options.CommandTtlSeconds);
        Assert.Equal(15, options.PairingTokenTtlMinutes);
    }

    /// <summary>T002-TC13 (added): binding the "Agent" section overrides configured values and
    /// keeps defaults for unset ones, mirroring the Program.cs Configure&lt;AgentOptions&gt; wiring.</summary>
    [Fact]
    public void AgentOptionsBindFromTheAgentSectionKeepingDefaultsForUnsetValues()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:PairingTokenTtlMinutes"] = "30",
        }).Build();
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<AgentOptions>(configuration.GetSection("Agent"));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AgentOptions>>().Value;
        Assert.Equal(30, options.PairingTokenTtlMinutes);
        Assert.Equal(10, options.PollIntervalSeconds);
        Assert.Equal(3, options.MissThreshold);
        Assert.Equal(300, options.CommandTtlSeconds);
    }

    /// <summary>T002-TC14 (added, AC1): a regenerated pairing token supersedes the previous one —
    /// pairing with the superseded token fails while the new one succeeds.</summary>
    [Fact]
    public async Task PairAsyncWithSupersededPairingTokenFails()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var service = new MachineAgentTokenService(db, Options.Create(new AgentOptions()), TimeProvider.System);
        var superseded = await service.GeneratePairingTokenAsync(machine.Id);
        var current = await service.GeneratePairingTokenAsync(machine.Id);

        Assert.Null(await service.PairAsync(superseded));
        var result = await service.PairAsync(current);
        Assert.NotNull(result);
        Assert.Equal(machine.Id, result.AgentId);
    }

    private static async Task<string> ReadPairingCiphertextAsync(WolaiDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"AgentPairingToken\" FROM \"Machines\"";
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ReadAgentCiphertextAsync(WolaiDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"AgentToken\" FROM \"Machines\"";
        return Assert.IsType<string>(await command.ExecuteScalarAsync());
    }
}