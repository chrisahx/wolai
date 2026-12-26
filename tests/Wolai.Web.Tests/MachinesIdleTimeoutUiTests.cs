using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolai.Web.Components.Pages;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Tests;

/// <summary>
/// T006-TC10 (AC6): the /machines idle-timeout field — blank saves null (disabled), a valid
/// positive integer saves and reloads, and 0/negative is rejected with a validation message
/// and not persisted. The save/load flow runs through the page's unchanged logic via the
/// WakeConfigurationTests reflection precedent (this repo has no circuit/form interaction
/// infra); the form markup contract is verified at source-structure level per the
/// MachinesAgentUiTests precedent.
/// </summary>
public sealed class MachinesIdleTimeoutUiTests
{
    [Fact]
    public async Task BlankIdleTimeoutSavesNullAndReloadsBlank()
    {
        await using var h = new PageHarness();
        var machine = TestDatabase.Machine();
        machine.IdleTimeoutSeconds = 300;
        await using (var db = h.Store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        await h.InitializeAsync();

        h.Invoke("EditMachine", Assert.Single(h.Machines));
        h.Draft.IdleTimeoutSeconds = null; // Blank disables idle power-off.
        await h.SaveAsync();

        Assert.False(h.Field<bool>("_hasError"));
        await using (var db = h.Store.Create())
            Assert.Null((await db.Machines.AsNoTracking().SingleAsync()).IdleTimeoutSeconds);
        // SaveAsync reloads the list: the reloaded draft shows blank.
        Assert.Null(Assert.Single(h.Machines).IdleTimeoutSeconds);
    }

    [Fact]
    public async Task ValidIdleTimeoutSavesAndReloads()
    {
        await using var h = new PageHarness();
        var machine = TestDatabase.Machine();
        await using (var db = h.Store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        await h.InitializeAsync();

        h.Invoke("EditMachine", Assert.Single(h.Machines));
        h.Draft.IdleTimeoutSeconds = 300;
        await h.SaveAsync();

        Assert.False(h.Field<bool>("_hasError"));
        await using (var db = h.Store.Create())
            Assert.Equal(300, (await db.Machines.AsNoTracking().SingleAsync()).IdleTimeoutSeconds);
        Assert.Equal(300, Assert.Single(h.Machines).IdleTimeoutSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task NonPositiveIdleTimeoutIsRejectedWithValidationMessage(int value)
    {
        await using var h = new PageHarness();
        var machine = TestDatabase.Machine();
        await using (var db = h.Store.Create())
        {
            db.Machines.Add(machine);
            await db.SaveChangesAsync();
        }
        await h.InitializeAsync();

        h.Invoke("EditMachine", Assert.Single(h.Machines));
        h.Draft.IdleTimeoutSeconds = value;
        await h.SaveAsync();

        Assert.True(h.Field<bool>("_hasError"));
        // The server-side Range validation (T001) surfaces through the save path.
        Assert.Contains("IdleTimeoutSeconds", h.Field<string?>("_message"));
        await using (var db = h.Store.Create())
            Assert.Null((await db.Machines.AsNoTracking().SingleAsync()).IdleTimeoutSeconds);
    }

    [Fact]
    public void IdleTimeoutFieldFollowsFormConventions()
    {
        var pagesDir = Path.Combine(ThemeFoundationTests.WebProjectRoot(), "Components", "Pages");
        var razor = File.ReadAllText(Path.Combine(pagesDir, "Machines.razor"));
        var codeBehind = File.ReadAllText(Path.Combine(pagesDir, "Machines.razor.cs"));
        var draft = File.ReadAllText(Path.Combine(pagesDir, "MachineDraft.cs"));

        // Nullable InputNumber bound to the draft field, positive-only, with the specified hint.
        Assert.Matches(new Regex(@"InputNumber @bind-Value=""_newMachine\.IdleTimeoutSeconds"" min=""1"""), razor);
        Assert.Contains("Seconds idle before automatic power-off. Blank = never.", razor);
        // The load projection carries the (non-secret) field into the draft.
        Assert.Contains("IdleTimeoutSeconds = m.IdleTimeoutSeconds", codeBehind);
        // The draft carries the nullable field and applies it before entity validation.
        Assert.Contains("public int? IdleTimeoutSeconds { get; set; }", draft);
        Assert.Contains("machine.IdleTimeoutSeconds = IdleTimeoutSeconds", draft);
    }

    /// <summary>The /machines page over a TestDatabase-backed scope factory, driven through
    /// its unchanged private logic per the WakeConfigurationTests precedent.</summary>
    private sealed class PageHarness : IAsyncDisposable
    {
        public TestDatabase Store { get; } = new();
        public Machines Page { get; }
        private readonly ServiceProvider _services;

        public PageHarness()
        {
            var services = new ServiceCollection();
            Store.Register(services);
            _services = services.BuildServiceProvider();
            Page = new Machines();
            Page.GetType().GetProperty("ScopeFactory", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Page, _services.GetRequiredService<IServiceScopeFactory>());
        }

        public Task InitializeAsync() => (Task)Page.GetType()
            .GetMethod("OnInitializedAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, [])!;

        public Task SaveAsync() => (Task)Page.GetType()
            .GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, [])!;

        public object Invoke(string method, params object[] args) => Page.GetType()
            .GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Page, args)!;

        public T Field<T>(string name) => (T)Page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Page)!;

        public List<MachineDraft> Machines => Field<List<MachineDraft>>("_machines");
        public MachineDraft Draft => Field<MachineDraft>("_newMachine");

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await Store.DisposeAsync();
        }
    }
}