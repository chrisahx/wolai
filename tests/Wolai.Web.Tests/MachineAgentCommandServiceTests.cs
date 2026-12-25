using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Services;

namespace Wolai.Web.Tests;

/// <summary>
/// T003-TC01..TC10 (+ added TC13..TC15): the MachineAgentCommandService command channel —
/// idempotent poweroff enqueue (D007), poll delivery with heartbeat bump and lazy per-machine
/// TTL sweep (D008), and machine-scoped idempotent result ack. Unit level over TestDatabase,
/// mirroring MachineAgentTokenServiceTests; the HTTP contract lives in AgentCommandEndpointTests.
/// </summary>
public sealed class MachineAgentCommandServiceTests
{
    /// <summary>T003-TC01 (AC1): enqueue is idempotent while a command is Pending or Delivered —
    /// every call returns the same command and exactly one row exists.</summary>
    [Fact]
    public async Task TryEnqueuePoweroffIsIdempotentWhilePendingOrDelivered()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);

        var first = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);
        var second = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(MachineAgentCommandStatus.Pending, first.Status);
        Assert.Equal(MachineAgentCommandType.Poweroff, first.Type);

        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var savedPending = await ReadCommandAsync(store, first.Id);
        Assert.Equal(MachineAgentCommandStatus.Pending, savedPending.Status);
        Assert.Equal(now.Ticks, savedPending.CreatedAtUtc.Ticks);
        // The D010 default TTL applies when no explicit TTL is given.
        Assert.Equal(now.AddSeconds(300).Ticks, savedPending.ExpiresAtUtc.Ticks);

        // Once delivered (still non-terminal), the dedup keeps returning the same command.
        await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);
        var third = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);
        Assert.Equal(first.Id, third.Id);
        Assert.Equal(MachineAgentCommandStatus.Delivered, (await ReadCommandAsync(store, first.Id)).Status);
        Assert.Equal(1, await CountCommandsAsync(store, machine.Id));
    }

    /// <summary>T003-TC02 (AC1): once the command reaches a terminal state the dedup releases —
    /// a later enqueue creates a new command instead of reusing the completed one.</summary>
    [Fact]
    public async Task TryEnqueuePoweroffAfterTerminalStateCreatesNewCommand()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var first = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);

        // The agent delivers and acks the command, reaching the terminal Completed state.
        var poll = await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);
        Assert.Single(poll);
        var ack = await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id], first.Id, success: true, note: "exited 0");
        Assert.Equal(AgentCommandAckResult.Acknowledged, ack);

        var second = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(MachineAgentCommandStatus.Pending, second.Status);
        Assert.Equal(2, await CountCommandsAsync(store, machine.Id));
    }

    /// <summary>T003-TC03 (AC2): a successful poll delivers unexpired Pending commands in
    /// CreatedAtUtc order with delivery timestamps and persists the heartbeat.</summary>
    [Fact]
    public async Task PollAsyncDeliversPendingCommandsInOrderAndBumpsLastSeenAt()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        machine.LastSeenAt = null;
        await using var harness = await CreateHarnessAsync(store, machine);
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var older = NewPendingCommand(machine.Id, now.AddSeconds(-10), now.AddSeconds(300));
        var newer = NewPendingCommand(machine.Id, now.AddSeconds(-5), now.AddSeconds(300));
        await using (var seed = store.Create())
        {
            seed.MachineAgentCommands.AddRange(older, newer);
            await seed.SaveChangesAsync();
        }

        var delivered = await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);

        Assert.Equal([older.Id, newer.Id], delivered.Select(x => x.Id));
        foreach (var command in delivered)
        {
            Assert.Equal(MachineAgentCommandStatus.Delivered, command.Status);
            Assert.Equal(now.Ticks, command.DeliveredAtUtc!.Value.Ticks);
        }
        // The delivery and the heartbeat are both persisted.
        var savedOlder = await ReadCommandAsync(store, older.Id);
        Assert.Equal(MachineAgentCommandStatus.Delivered, savedOlder.Status);
        Assert.Equal(now.Ticks, savedOlder.DeliveredAtUtc!.Value.Ticks);
        await using (var verify = store.Create())
        {
            var saved = await verify.Machines.AsNoTracking().SingleAsync();
            Assert.NotNull(saved.LastSeenAt);
            Assert.Equal(now.Ticks, saved.LastSeenAt!.Value.Ticks);
        }
    }

    /// <summary>T003-TC04 (AC2): an empty queue still counts as a heartbeat — the poll succeeds
    /// with an empty list and overwrites a stale LastSeenAt.</summary>
    [Fact]
    public async Task PollAsyncWithEmptyQueueStillBumpsLastSeenAt()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        // A stale heartbeat predating this poll must be overwritten.
        var tracked = await harness.Db.Machines.SingleAsync(x => x.Id == machine.Id);
        tracked.LastSeenAt = now.AddHours(-1);
        await harness.Db.SaveChangesAsync();

        var delivered = await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);

        Assert.Empty(delivered);
        await using var verify = store.Create();
        var saved = await verify.Machines.AsNoTracking().SingleAsync();
        Assert.NotNull(saved.LastSeenAt);
        Assert.Equal(now.Ticks, saved.LastSeenAt!.Value.Ticks);
    }

    /// <summary>T003-TC05 (AC3): a poll lazily expires overdue Pending/Delivered commands and
    /// never returns them; the expiry boundary (exactly ExpiresAt) is inclusive.</summary>
    [Fact]
    public async Task PollAsyncLazilyExpiresOverdueCommands()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var overdue = NewPendingCommand(machine.Id, now.AddSeconds(-600), now.AddSeconds(-1));
        var fresh = NewPendingCommand(machine.Id, now.AddSeconds(-5), now.AddSeconds(300));
        await using (var seed = store.Create())
        {
            seed.MachineAgentCommands.AddRange(overdue, fresh);
            await seed.SaveChangesAsync();
        }

        var delivered = await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);

        // Only the unexpired command is delivered; the overdue one is never returned.
        var command = Assert.Single(delivered);
        Assert.Equal(fresh.Id, command.Id);
        Assert.Equal(MachineAgentCommandStatus.Expired, (await ReadCommandAsync(store, overdue.Id)).Status);
        Assert.Equal(MachineAgentCommandStatus.Delivered, (await ReadCommandAsync(store, fresh.Id)).Status);

        // Boundary: advancing to exactly ExpiresAt expires the delivered command on the next poll.
        harness.Clock.Advance(TimeSpan.FromSeconds(300));
        var second = await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);
        Assert.Empty(second);
        Assert.Equal(MachineAgentCommandStatus.Expired, (await ReadCommandAsync(store, fresh.Id)).Status);
    }

    /// <summary>T003-TC06 (AC4): a poll with a wrong, missing, cross-machine or revoked token is
    /// rejected with no state change — no heartbeat bump and no delivery.</summary>
    [Fact]
    public async Task PollAsyncRejectsWrongAndCrossMachineTokens()
    {
        await using var store = new TestDatabase();
        var machineA = TestDatabase.Machine();
        machineA.Name = "machine-a";
        var machineB = TestDatabase.Machine();
        machineB.Name = "machine-b";
        await using var harness = await CreateHarnessAsync(store, machineA, machineB);
        var pending = await harness.Service.TryEnqueuePoweroffAsync(machineA.Id);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Service.PollAsync(machineA.Id, "wrong-token"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Service.PollAsync(machineA.Id, harness.AgentTokens[machineB.Id]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Service.PollAsync(machineA.Id, null));

        // No state change: no heartbeat and the command is still Pending.
        await using (var verify = store.Create())
        {
            var saved = await verify.Machines.AsNoTracking().SingleAsync(x => x.Id == machineA.Id);
            Assert.Null(saved.LastSeenAt);
        }
        Assert.Equal(MachineAgentCommandStatus.Pending, (await ReadCommandAsync(store, pending.Id)).Status);

        // A revoked token is rejected the same way (AC4), via the same machine-scoped validation.
        await harness.TokenService.RevokeAgentAsync(machineA.Id);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => harness.Service.PollAsync(machineA.Id, harness.AgentTokens[machineA.Id]));
    }

    /// <summary>T003-TC07 (AC5): acking a delivered command completes it with timestamp and
    /// note (truncated at 500); re-acking is a successful no-op that changes nothing.</summary>
    [Fact]
    public async Task AckAsyncCompletesCommandIdempotentlyAndTruncatesNote()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var command = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);
        await harness.Service.PollAsync(machine.Id, harness.AgentTokens[machine.Id]);
        var now = harness.Clock.GetUtcNow().UtcDateTime;

        var result = await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id],
            command.Id, success: true, note: new string('x', 600));
        Assert.Equal(AgentCommandAckResult.Acknowledged, result);

        var saved = await ReadCommandAsync(store, command.Id);
        Assert.Equal(MachineAgentCommandStatus.Completed, saved.Status);
        Assert.Equal(now.Ticks, saved.CompletedAtUtc!.Value.Ticks);
        Assert.Equal(new string('x', 500), saved.ResultNote);

        // Idempotent re-ack with a different note: success without change.
        var again = await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id],
            command.Id, success: true, note: "second note");
        Assert.Equal(AgentCommandAckResult.AlreadyCompleted, again);
        var unchanged = await ReadCommandAsync(store, command.Id);
        Assert.Equal(new string('x', 500), unchanged.ResultNote);
        Assert.Equal(now.Ticks, unchanged.CompletedAtUtc!.Value.Ticks);
    }

    /// <summary>T003-TC08 (AC5): acking an expired command fails as stale and leaves it Expired;
    /// a command that expired before its ack is swept by the ack itself (D008).</summary>
    [Fact]
    public async Task AckAsyncOnExpiredCommandFails()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var now = harness.Clock.GetUtcNow().UtcDateTime;
        var expired = NewPendingCommand(machine.Id, now.AddSeconds(-600), now.AddSeconds(-300));
        expired.Status = MachineAgentCommandStatus.Expired;
        var stale = NewPendingCommand(machine.Id, now.AddSeconds(-600), now.AddSeconds(-1));
        await using (var seed = store.Create())
        {
            seed.MachineAgentCommands.AddRange(expired, stale);
            await seed.SaveChangesAsync();
        }

        // Already-expired: the ack fails and nothing changes.
        Assert.Equal(AgentCommandAckResult.Expired,
            await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id], expired.Id, success: true, note: null));
        var untouched = await ReadCommandAsync(store, expired.Id);
        Assert.Equal(MachineAgentCommandStatus.Expired, untouched.Status);
        Assert.Null(untouched.CompletedAtUtc);

        // Pending past its TTL: the ack's lazy sweep expires it, then the ack fails.
        Assert.Equal(AgentCommandAckResult.Expired,
            await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id], stale.Id, success: true, note: null));
        Assert.Equal(MachineAgentCommandStatus.Expired, (await ReadCommandAsync(store, stale.Id)).Status);
    }

    /// <summary>T003-TC09 (AC5): a command belonging to another machine cannot be acked —
    /// 404-equivalent failure with the foreign command untouched.</summary>
    [Fact]
    public async Task AckAsyncOnForeignCommandFailsWithoutChange()
    {
        await using var store = new TestDatabase();
        var machineA = TestDatabase.Machine();
        machineA.Name = "machine-a";
        var machineB = TestDatabase.Machine();
        machineB.Name = "machine-b";
        await using var harness = await CreateHarnessAsync(store, machineA, machineB);
        var foreign = await harness.Service.TryEnqueuePoweroffAsync(machineB.Id);

        // Machine A's valid token cannot reach machine B's command.
        Assert.Equal(AgentCommandAckResult.NotFound,
            await harness.Service.AckAsync(machineA.Id, harness.AgentTokens[machineA.Id], foreign.Id, success: true, note: "pwned"));
        var untouched = await ReadCommandAsync(store, foreign.Id);
        Assert.Equal(MachineAgentCommandStatus.Pending, untouched.Status);
        Assert.Null(untouched.CompletedAtUtc);
        Assert.Null(untouched.ResultNote);

        // Positive control: the owning machine can ack it.
        Assert.Equal(AgentCommandAckResult.Acknowledged,
            await harness.Service.AckAsync(machineB.Id, harness.AgentTokens[machineB.Id], foreign.Id, success: true, note: "exited 0"));
    }

    /// <summary>T003-TC10 (AC6): the power service enqueues through the command service and
    /// mirrors the wake service's missing-machine contract.</summary>
    [Fact]
    public async Task PowerOffAsyncEnqueuesAndRejectsMissingMachine()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var power = new MachinePowerService(harness.Db, harness.Service);

        var command = await power.PowerOffAsync(machine.Id);

        Assert.Equal(machine.Id, command.MachineId);
        Assert.Equal(MachineAgentCommandType.Poweroff, command.Type);
        Assert.Equal(MachineAgentCommandStatus.Pending, command.Status);
        Assert.Equal(MachineAgentCommandStatus.Pending, (await ReadCommandAsync(store, command.Id)).Status);

        await Assert.ThrowsAsync<InvalidOperationException>(() => power.PowerOffAsync(Guid.NewGuid()));
    }

    /// <summary>T003-TC13 (added, T001 review carry-forward): command Type/Status values are
    /// validated at the persistence boundary — an out-of-range enum never saves.</summary>
    [Theory]
    [InlineData(false)] // undefined Type
    [InlineData(true)]  // undefined Status
    public async Task CommandEnumValuesAreValidatedBeforePersisting(bool undefinedStatus)
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using (var seed = store.Create())
        {
            seed.Machines.Add(machine);
            await seed.SaveChangesAsync();
        }
        await using var db = store.Create();
        var now = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        db.MachineAgentCommands.Add(new MachineAgentCommand
        {
            MachineId = machine.Id,
            Type = undefinedStatus ? MachineAgentCommandType.Poweroff : (MachineAgentCommandType)99,
            Status = undefinedStatus ? (MachineAgentCommandStatus)99 : MachineAgentCommandStatus.Pending,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddSeconds(300)
        });
        await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
    }

    /// <summary>T003-TC14 (added, D010): an explicit TTL overrides the configured default on
    /// enqueue.</summary>
    [Fact]
    public async Task TryEnqueuePoweroffHonorsExplicitTtl()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var now = harness.Clock.GetUtcNow().UtcDateTime;

        var command = await harness.Service.TryEnqueuePoweroffAsync(machine.Id, ttlSeconds: 60);

        Assert.Equal(now.AddSeconds(60).Ticks, command.ExpiresAtUtc.Ticks);
        Assert.Equal(now.AddSeconds(60).Ticks, (await ReadCommandAsync(store, command.Id)).ExpiresAtUtc.Ticks);
    }

    /// <summary>T003-TC15 (added, AC5): a command acked before delivery (never polled) still
    /// completes — Pending is ackable while unexpired.</summary>
    [Fact]
    public async Task AckAsyncOnUndeliveredPendingCommandCompletesIt()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        await using var harness = await CreateHarnessAsync(store, machine);
        var command = await harness.Service.TryEnqueuePoweroffAsync(machine.Id);

        var result = await harness.Service.AckAsync(machine.Id, harness.AgentTokens[machine.Id],
            command.Id, success: false, note: "sudo refused");

        Assert.Equal(AgentCommandAckResult.Acknowledged, result);
        var saved = await ReadCommandAsync(store, command.Id);
        Assert.Equal(MachineAgentCommandStatus.Completed, saved.Status);
        Assert.NotNull(saved.CompletedAtUtc);
        Assert.Equal("sudo refused", saved.ResultNote);
    }

    private static MachineAgentCommand NewPendingCommand(Guid machineId, DateTime createdUtc, DateTime expiresUtc) =>
        new()
        {
            MachineId = machineId,
            Type = MachineAgentCommandType.Poweroff,
            Status = MachineAgentCommandStatus.Pending,
            CreatedAtUtc = createdUtc,
            ExpiresAtUtc = expiresUtc
        };

    private static async Task<MachineAgentCommand> ReadCommandAsync(TestDatabase store, Guid commandId)
    {
        await using var db = store.Create();
        return await db.MachineAgentCommands.AsNoTracking().SingleAsync(x => x.Id == commandId);
    }

    private static async Task<int> CountCommandsAsync(TestDatabase store, Guid machineId)
    {
        await using var db = store.Create();
        return await db.MachineAgentCommands.CountAsync(x => x.MachineId == machineId);
    }

    /// <summary>A seeded database, the service under test on a fake clock and one paired agent
    /// token per machine, mirroring the MachineAgentTokenService test wiring.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        public required WolaiDbContext Db { get; init; }
        public required MachineAgentTokenService TokenService { get; init; }
        public required MachineAgentCommandService Service { get; init; }
        public required FakeTimeProvider Clock { get; init; }
        public required Dictionary<Guid, string> AgentTokens { get; init; }

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }

    private static async Task<Harness> CreateHarnessAsync(TestDatabase store, params Machine[] machines)
    {
        await using (var seed = store.Create())
        {
            seed.Machines.AddRange(machines);
            await seed.SaveChangesAsync();
        }
        var db = store.Create();
        var clock = new FakeTimeProvider();
        var options = Options.Create(new AgentOptions());
        var tokens = new MachineAgentTokenService(db, options, clock);
        var agentTokens = new Dictionary<Guid, string>();
        foreach (var machine in machines)
        {
            var pairingToken = await tokens.GeneratePairingTokenAsync(machine.Id);
            var paired = await tokens.PairAsync(pairingToken);
            Assert.NotNull(paired);
            agentTokens[machine.Id] = paired.AgentToken;
        }
        return new Harness
        {
            Db = db,
            TokenService = tokens,
            Service = new MachineAgentCommandService(db, options, tokens, clock),
            Clock = clock,
            AgentTokens = agentTokens
        };
    }
}