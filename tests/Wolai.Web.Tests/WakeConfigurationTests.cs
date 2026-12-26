using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Wolai.Web.Components.Pages;
using Wolai.Web.Data;
using Wolai.Web.Data.Models;
using Wolai.Web.Proxy;

namespace Wolai.Web.Tests;

public sealed class WakeConfigurationTests
{
    [Fact]
    public async Task SettingsRoundTripAndHealthPathCannotBeRemovedWhileEnabled()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine);
        provider.HealthCheckPath = "/health";
        var model = new Model { Name = "backend" };
        provider.Models.Add(model);
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            db.VirtualModels.Add(new VirtualModel { Name = "public", Targets = [new VirtualModelTarget
            {
                Model = model, WakeOnRequest = true, WakeDeadlineSeconds = 240,
                ReadinessPollSeconds = 3, ReadinessTimeoutSeconds = 7, WakeCooldownSeconds = 60,
                MaxWaitingRequests = 12, RetryAfterSeconds = 45
            }] });
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            var target = await db.Set<VirtualModelTarget>().SingleAsync();
            Assert.Equal(new WakePolicy(true, 240, 3, 7, 60, 12, 45), WakePolicy.From(target));
            var saved = await db.InferenceProviders.SingleAsync();
            saved.HealthCheckPath = null;
            await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task EnablingWithoutHealthPathIsRejected()
    {
        await using var store = new TestDatabase();
        await using var db = store.Create();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine);
        var model = new Model { Name = "backend" };
        provider.Models.Add(model);
        db.Machines.Add(machine);
        db.VirtualModels.Add(new VirtualModel { Name = "public", Targets = [new VirtualModelTarget { Model = model, WakeOnRequest = true }] });
        await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [InlineData(0, 2, 5, 30, 20, 30)]
    [InlineData(180, 0, 5, 30, 20, 30)]
    [InlineData(180, 2, 31, 30, 20, 30)]
    [InlineData(180, 2, 5, 0, 20, 30)]
    [InlineData(180, 2, 5, 30, 101, 30)]
    [InlineData(180, 2, 5, 30, 20, 0)]
    [InlineData(2, 2, 5, 30, 20, 30)]
    public void InvalidSettingsAreRejected(int deadline, int poll, int timeout, int cooldown, int maxWaiting, int retry)
    {
        var target = new VirtualModelTarget { WakeDeadlineSeconds = deadline, ReadinessPollSeconds = poll,
            ReadinessTimeoutSeconds = timeout, WakeCooldownSeconds = cooldown, MaxWaitingRequests = maxWaiting, RetryAfterSeconds = retry };
        Assert.Throws<ValidationException>(() => Validator.ValidateObject(target, new ValidationContext(target), true));
    }

    [Fact]
    public async Task ProxyPageEditsAreIsolatedAndSaveAllSettings()
    {
        await using var store = new TestDatabase();
        await using (var db = store.Create())
        {
            var machine = TestDatabase.Machine();
            var provider = TestDatabase.Provider(machine, token: "never-display");
            provider.HealthCheckPath = "/health";
            var model = new Model { Name = "backend" };
            provider.Models.Add(model);
            db.Machines.Add(machine);
            db.VirtualModels.Add(new VirtualModel { Name = "public", Targets = [new VirtualModelTarget { Model = model }] });
            await db.SaveChangesAsync();
        }
        var services = new ServiceCollection();
        store.Register(services);
        services.AddSingleton<ProxyConfiguration>();
        using var root = services.BuildServiceProvider();
        var page = new Wolai.Web.Components.Pages.Proxy();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        page.GetType().GetProperty("ScopeFactory", flags)!.SetValue(page, root.GetRequiredService<IServiceScopeFactory>());
        page.GetType().GetProperty("Configuration", flags)!.SetValue(page, root.GetRequiredService<ProxyConfiguration>());
        object? Invoke(string method, params object[] args) => page.GetType().GetMethod(method, flags)!.Invoke(page, args);
        T Field<T>(string field) => (T)page.GetType().GetField(field, flags)!.GetValue(page)!;
        await (Task)Invoke("OnInitializedAsync")!;
        var original = Assert.Single(Field<List<VirtualModel>>("_models"));
        Assert.All(Field<List<Model>>("_backends"), x => Assert.Null(x.InferenceProvider.BearerToken));
        Invoke("Edit", original);
        var settings = Assert.Single(Field<Dictionary<Guid, VirtualModelTarget>>("_wakeSettings")).Value;
        settings.WakeOnRequest = true;
        settings.WakeDeadlineSeconds = 300;
        Assert.False(original.Targets.Single().WakeOnRequest);
        Invoke("Cancel");
        await using (var db = store.Create()) Assert.False((await db.Set<VirtualModelTarget>().SingleAsync()).WakeOnRequest);
        Invoke("Edit", original);
        settings = Assert.Single(Field<Dictionary<Guid, VirtualModelTarget>>("_wakeSettings")).Value;
        settings.WakeOnRequest = true;
        settings.WakeDeadlineSeconds = 300;
        await (Task)Invoke("SaveAsync")!;
        Assert.False(Field<bool>("_hasError"));
        await using (var db = store.Create())
        {
            var saved = await db.Set<VirtualModelTarget>().SingleAsync();
            Assert.True(saved.WakeOnRequest);
            Assert.Equal(300, saved.WakeDeadlineSeconds);
        }
    }

    [Fact]
    public async Task IncrementalMigrationPreservesExistingTargetsAndBackfillsDefaults()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        // Migrations are generated for PostgreSQL; ignore only the cross-provider model comparison.
        var options = new DbContextOptionsBuilder<WolaiDbContext>().UseSqlite(connection)
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)).Options;
        await using var db = new WolaiDbContext(options, new EphemeralDataProtectionProvider());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261223071436_InitialProviderSchema");
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine);
        var model = new Model { Name = "backend" };
        provider.Models.Add(model);
        var vm = new VirtualModel { Name = "existing" };
        // The Machines schema at this migration point predates later additive columns, so
        // the legacy row is inserted directly; Attach then tracks it without re-inserting.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"Machines\" (\"Id\", \"Name\", \"Description\", \"IpAddress\", \"MacAddress\") VALUES ({machine.Id}, {machine.Name}, {machine.Description}, {machine.IpAddress}, {machine.MacAddress})");
        db.Machines.Attach(machine);
        provider.MachineId = machine.Id;
        db.InferenceProviders.Add(provider);
        db.Models.Add(model);
        db.VirtualModels.Add(vm);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"VirtualModelTarget\" (\"VirtualModelId\", \"ModelId\") VALUES ({vm.Id}, {model.Id})");
        await migrator.MigrateAsync();
        var target = await db.Set<VirtualModelTarget>().SingleAsync();
        Assert.Equal(model.Id, target.ModelId);
        Assert.Equal(new WakePolicy(false, 180, 2, 5, 30, 20, 30), WakePolicy.From(target));
    }
}
