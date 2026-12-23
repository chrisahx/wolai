using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Wolai.Web.Components.Pages;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

public sealed class ProviderModelTests
{
    [Fact]
    public async Task HierarchyAndEncryptedTokenRoundTripAndPersistedKeys()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine, token: "secret-token-123");
        provider.Models.Add(new Model { Name = "small-a" });
        provider.Models.Add(new Model { Name = "small-b" });
        TestDatabase.Provider(machine, "Strata").Models.Add(new Model { Name = "big" });
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT \"BearerToken\" FROM \"InferenceProviders\" WHERE \"BearerToken\" IS NOT NULL";
            var ciphertext = Assert.IsType<string>(await command.ExecuteScalarAsync());
            Assert.DoesNotContain("secret-token-123", ciphertext);
        }
        await using (var db = store.CreateWithReloadedKeys())
        {
            var saved = await db.Machines.Include(x => x.Providers).ThenInclude(x => x.Models).SingleAsync();
            Assert.Equal(2, saved.Providers.Count);
            Assert.Equal(3, saved.Providers.Sum(p => p.Models.Count));
            Assert.Equal("secret-token-123", saved.Providers.Single(p => p.Id == provider.Id).BearerToken);
        }
    }

    [Theory]
    [InlineData("bad\r\nheader")]
    [InlineData("Bearer token")]
    [InlineData("")]
    [InlineData("white space")]
    public async Task RejectsInvalidBearerTokens(string token)
    {
        await using var store = new TestDatabase();
        await using var db = store.Create();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine);
        provider.AuthenticationType = ProviderAuthenticationType.Bearer;
        provider.BearerToken = token;
        db.Machines.Add(machine);
        await Assert.ThrowsAsync<ValidationException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [InlineData("//evil.example/health")]
    [InlineData("https://evil.example/health")]
    [InlineData("/\\evil.example")]
    [InlineData("/health#fragment")]
    public void RejectsExternalHealthPaths(string path)
    {
        var provider = TestDatabase.Provider(TestDatabase.Machine());
        provider.HealthCheckPath = path;
        Assert.Throws<ValidationException>(() => Validator.ValidateObject(provider, new ValidationContext(provider), true));
    }

    [Fact]
    public async Task ReferencedModelsPreventDeletingProviderAndMachine()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine);
        var model = new Model { Name = "small" };
        provider.Models.Add(model);
        await using (var db = store.Create())
        {
            db.Machines.Add(machine);
            db.VirtualModels.Add(new VirtualModel { Name = "public", Targets = [new VirtualModelTarget { Model = model }] });
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            db.InferenceProviders.Remove((await db.InferenceProviders.FindAsync(provider.Id))!);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = store.Create())
        {
            db.Machines.Remove((await db.Machines.FindAsync(machine.Id))!);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = store.Create())
        {
            db.VirtualModels.Remove(await db.VirtualModels.SingleAsync());
            await db.SaveChangesAsync();
            db.Machines.Remove((await db.Machines.FindAsync(machine.Id))!);
            await db.SaveChangesAsync();
            Assert.Empty(await db.Models.ToListAsync());
            Assert.Empty(await db.InferenceProviders.ToListAsync());
        }
    }

    [Fact]
    public async Task DraftRetainsReplacesRemovesTokenAndSynchronizesNestedModels()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        var provider = TestDatabase.Provider(machine, token: "original");
        provider.Models.Add(new Model { Name = "old-model" });
        await using (var db = store.Create()) { db.Machines.Add(machine); await db.SaveChangesAsync(); }
        var draft = new MachineDraft
        {
            Id = machine.Id, Name = machine.Name, IpAddress = machine.IpAddress, MacAddress = machine.MacAddress,
            Providers = [new ProviderDraft { Id = provider.Id, Name = provider.Name, Type = provider.Type,
                AuthenticationType = ProviderAuthenticationType.Bearer, HasToken = true,
                Models = [new ModelDraft { Name = "new-model" }] }]
        };
        async Task Save()
        {
            await using var db = store.Create();
            var tracked = await db.Machines.Include(m => m.Providers).ThenInclude(p => p.Models).Include(m => m.HealthChecks).SingleAsync();
            draft.ApplyTo(tracked, db);
            await db.SaveChangesAsync();
        }
        await Save();
        await using (var db = store.Create())
        {
            var saved = await db.InferenceProviders.Include(p => p.Models).SingleAsync();
            Assert.Equal("original", saved.BearerToken);
            Assert.Equal("new-model", Assert.Single(saved.Models).Name);
        }
        draft.Providers[0].NewToken = "replacement";
        await Save();
        await using (var db = store.Create()) Assert.Equal("replacement", (await db.InferenceProviders.SingleAsync()).BearerToken);
        draft.Providers[0].NewToken = null;
        draft.Providers[0].AuthenticationType = ProviderAuthenticationType.None;
        await Save();
        await using (var db = store.Create()) Assert.Null((await db.InferenceProviders.SingleAsync()).BearerToken);
    }

    [Fact]
    public async Task PageProjectionAndCancelNeverExposeSavedToken()
    {
        await using var store = new TestDatabase();
        var machine = TestDatabase.Machine();
        TestDatabase.Provider(machine, token: "never-display-me");
        await using (var db = store.Create()) { db.Machines.Add(machine); await db.SaveChangesAsync(); }
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        store.Register(services);
        using var root = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var page = new Machines();
        Set(page, "ScopeFactory", root.GetService(typeof(Microsoft.Extensions.DependencyInjection.IServiceScopeFactory))!);
        await (Task)Invoke(page, "OnInitializedAsync")!;
        var machines = Field<List<MachineDraft>>(page, "_machines");
        Assert.DoesNotContain("never-display-me", System.Text.Json.JsonSerializer.Serialize(machines));
        Assert.True(machines[0].Providers[0].HasToken);
        Invoke(page, "EditMachine", machines[0]);
        Field<MachineDraft>(page, "_newMachine").Providers[0].NewToken = "discarded";
        Invoke(page, "Cancel");
        Assert.Null(machines[0].Providers[0].NewToken);
        Assert.Empty(Field<MachineDraft>(page, "_newMachine").Providers);
    }

    [Fact]
    public async Task DraftCreatesMachineAndCanAddAndRemoveProvidersAndChecks()
    {
        await using var store = new TestDatabase();
        var draft = new MachineDraft
        {
            Name = "new", IpAddress = "127.0.0.1", MacAddress = "00:11:22:33:44:55",
            Providers = [new ProviderDraft { Name = "A", Type = "llama.cpp",
                Models = [new ModelDraft { Name = "a" }] }],
            HealthChecks = [new HealthCheck { Name = "ping", Target = "127.0.0.1" }]
        };
        await using (var db = store.Create())
        {
            var machine = new Machine { Id = draft.Id };
            draft.ApplyTo(machine, db);
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        draft.Providers.Clear();
        draft.Providers.Add(new ProviderDraft { Name = "B", Type = "Strata", AuthenticationType = ProviderAuthenticationType.Bearer,
            NewToken = "new-secret", Models = [new ModelDraft { Name = "b" }] });
        draft.HealthChecks.Clear();
        draft.HealthChecks.Add(new HealthCheck { Name = "http", Type = HealthCheckType.Http, Target = "http://127.0.0.1/health" });
        await using (var db = store.Create())
        {
            var machine = await db.Machines.Include(m => m.Providers).ThenInclude(p => p.Models).Include(m => m.HealthChecks).SingleAsync();
            draft.ApplyTo(machine, db);
            await db.SaveChangesAsync();
        }
        await using (var db = store.Create())
        {
            Assert.Equal("B", (await db.InferenceProviders.SingleAsync()).Name);
            Assert.Equal("b", (await db.Models.SingleAsync()).Name);
            Assert.Equal("http", (await db.HealthChecks.SingleAsync()).Name);
        }
    }

    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object[] args) => target.GetType().GetMethod(name,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(target, args);
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name,
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(target)!;
}
