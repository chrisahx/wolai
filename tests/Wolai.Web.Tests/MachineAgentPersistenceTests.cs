using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

public sealed class MachineAgentPersistenceTests
{
    [Fact]
    public async Task AgentTokensPersistEncryptedAndRoundTripAsPlaintext()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        machine.AgentToken = "agent-secret-1";
        machine.AgentTokenIssuedAt = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        machine.AgentPairingToken = "pair-secret-1";
        machine.AgentPairingTokenExpiresAt = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"AgentToken\" FROM \"Machines\"";
            var agentCiphertext = Assert.IsType<string>(await command.ExecuteScalarAsync());
            command.CommandText = "SELECT \"AgentPairingToken\" FROM \"Machines\"";
            var pairingCiphertext = Assert.IsType<string>(await command.ExecuteScalarAsync());
            Assert.DoesNotContain("agent-secret-1", agentCiphertext);
            Assert.DoesNotContain("pair-secret-1", pairingCiphertext);
        }
        await using (var db = store.Create())
        {
            var saved = await db.Machines.SingleAsync();
            Assert.Equal("agent-secret-1", saved.AgentToken);
            Assert.Equal("pair-secret-1", saved.AgentPairingToken);
            Assert.Equal(machine.AgentTokenIssuedAt, saved.AgentTokenIssuedAt);
            Assert.Equal(machine.AgentPairingTokenExpiresAt, saved.AgentPairingTokenExpiresAt);
        }
    }

    [Fact]
    public async Task NewNullableAgentFieldsRoundTripAsNullWithoutConverterErrors()
    {
        await using var store = new TestDatabase();
        await using (var db = store.Create())
        {
            db.Machines.Add(TestDatabase.Machine());
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            var saved = await db.Machines.SingleAsync();
            Assert.Null(saved.AgentToken);
            Assert.Null(saved.AgentTokenIssuedAt);
            Assert.Null(saved.AgentPairingToken);
            Assert.Null(saved.AgentPairingTokenExpiresAt);
            Assert.Null(saved.LastSeenAt);
            Assert.Null(saved.IdleTimeoutSeconds);
        }
    }

    [Fact]
    public async Task AgentTokensRoundTripAcrossContextsWithReloadedKeyRing()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        machine.AgentToken = "agent-secret-1";
        machine.AgentPairingToken = "pair-secret-1";
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        await using (var db = store.CreateWithReloadedKeys())
        {
            var saved = await db.Machines.SingleAsync();
            Assert.Equal("agent-secret-1", saved.AgentToken);
            Assert.Equal("pair-secret-1", saved.AgentPairingToken);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task IdleTimeoutSecondsRejectsNonPositiveValuesWhenSet(int seconds)
    {
        await using var store = new TestDatabase();
        await using var db = store.Create();
        var machine = TestDatabase.Machine();
        machine.IdleTimeoutSeconds = seconds;
        db.Machines.Add(machine);
        await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task IdleTimeoutSecondsNullSavesSuccessfully()
    {
        await using var store = new TestDatabase();
        await using (var db = store.Create())
        {
            var machine = TestDatabase.Machine();
            machine.IdleTimeoutSeconds = null;
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            Assert.Null((await db.Machines.SingleAsync()).IdleTimeoutSeconds);
        }
    }

    [Fact]
    public async Task CommandsRoundTripWithEnumStringsAndAllFields()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var created = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        var expires = created.AddSeconds(300);
        var delivered = created.AddSeconds(5);
        var completed = created.AddSeconds(9);
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            db.MachineAgentCommands.AddRange(
                new MachineAgentCommand { MachineId = machine.Id, Type = MachineAgentCommandType.Poweroff,
                    Status = MachineAgentCommandStatus.Pending, CreatedAtUtc = created, ExpiresAtUtc = expires },
                new MachineAgentCommand { MachineId = machine.Id, Type = MachineAgentCommandType.Poweroff,
                    Status = MachineAgentCommandStatus.Completed, CreatedAtUtc = created, ExpiresAtUtc = expires,
                    DeliveredAtUtc = delivered, CompletedAtUtc = completed, ResultNote = "systemctl poweroff exited 0" });
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            var commands = await db.MachineAgentCommands.Where(c => c.MachineId == machine.Id).ToListAsync();
            Assert.Equal(2, commands.Count);
            var pending = commands.Single(c => c.Status == MachineAgentCommandStatus.Pending);
            Assert.Equal(MachineAgentCommandType.Poweroff, pending.Type);
            Assert.Equal(created, pending.CreatedAtUtc);
            Assert.Equal(expires, pending.ExpiresAtUtc);
            Assert.Null(pending.DeliveredAtUtc);
            Assert.Null(pending.CompletedAtUtc);
            Assert.Null(pending.ResultNote);
            var done = commands.Single(c => c.Status == MachineAgentCommandStatus.Completed);
            Assert.Equal(delivered, done.DeliveredAtUtc);
            Assert.Equal(completed, done.CompletedAtUtc);
            Assert.Equal("systemctl poweroff exited 0", done.ResultNote);
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"Type\" FROM \"MachineAgentCommands\" WHERE \"Status\" = 'Pending'";
            Assert.Equal("Poweroff", Assert.IsType<string>(await command.ExecuteScalarAsync()));
            command.CommandText = "SELECT \"Status\" FROM \"MachineAgentCommands\" WHERE \"Status\" = 'Completed'";
            Assert.Equal("Completed", Assert.IsType<string>(await command.ExecuteScalarAsync()));
            var entityType = db.Model.FindEntityType(typeof(MachineAgentCommand))!;
            Assert.Contains(entityType.GetIndexes(),
                index => index.Properties.Select(property => property.Name).SequenceEqual(["MachineId", "Status"]));
        }
    }

    [Fact]
    public async Task DeletingMachineCascadesAgentCommands()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var created = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            db.MachineAgentCommands.Add(new MachineAgentCommand
            { MachineId = machine.Id, CreatedAtUtc = created, ExpiresAtUtc = created.AddSeconds(300) });
            await db.SaveChangesAsync();
            Assert.Single(await db.MachineAgentCommands.ToListAsync());
        }
        await using (var db = store.Create())
        {
            db.Machines.Remove((await db.Machines.FindAsync(machine.Id))!);
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            Assert.Empty(await db.MachineAgentCommands.ToListAsync());
        }
    }

    [Fact]
    public async Task EnsureCreatedSchemaIncludesAgentColumnsAndCommandTable()
    {
        await using var store = new TestDatabase();
        await using var db = store.Create();
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'MachineAgentCommands'";
        Assert.Equal("MachineAgentCommands", Assert.IsType<string>(await command.ExecuteScalarAsync()));
        command.CommandText = "PRAGMA table_info('Machines')";
        var columns = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                columns.Add(Assert.IsType<string>(reader["name"]));
        Assert.Contains("AgentToken", columns);
        Assert.Contains("AgentTokenIssuedAt", columns);
        Assert.Contains("AgentPairingToken", columns);
        Assert.Contains("AgentPairingTokenExpiresAt", columns);
        Assert.Contains("LastSeenAt", columns);
        Assert.Contains("IdleTimeoutSeconds", columns);
        var created = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        var machine = TestDatabase.Machine();
        db.Machines.Add(machine);
        db.MachineAgentCommands.Add(new MachineAgentCommand
        { MachineId = machine.Id, CreatedAtUtc = created, ExpiresAtUtc = created.AddSeconds(300) });
        await db.SaveChangesAsync();
        var saved = await db.MachineAgentCommands.SingleAsync();
        Assert.Equal(machine.Id, saved.MachineId);
        Assert.Equal(MachineAgentCommandStatus.Pending, saved.Status);
    }
}