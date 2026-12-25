using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Wolai.Web.Data;

// Design-time entry point for `dotnet ef` so migrations can be generated without
// running the app, whose host requires a live database and Aspire service discovery.
// Migrations are generated for PostgreSQL; the placeholder connection string is
// never connected to during `migrations add`.
public sealed class WolaiDbContextFactory : IDesignTimeDbContextFactory<WolaiDbContext>
{
    public WolaiDbContext CreateDbContext(string[] args) => new(
        new DbContextOptionsBuilder<WolaiDbContext>()
            .UseNpgsql("Host=localhost;Database=wolai")
            .Options,
        new EphemeralDataProtectionProvider());
}