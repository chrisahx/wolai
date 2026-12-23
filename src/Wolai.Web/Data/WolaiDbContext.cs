using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Wolai.Web.Data.Models;

namespace Wolai.Web.Data;

public class WolaiDbContext(
    DbContextOptions<WolaiDbContext> options,
    IDataProtectionProvider dataProtectionProvider) : DbContext(options)
{
    public DbSet<UnifiCredentials> UnifiCredentials => Set<UnifiCredentials>();
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<Model> Models => Set<Model>();
    public DbSet<VirtualModel> VirtualModels => Set<VirtualModel>();
    public DbSet<HealthCheck> HealthChecks => Set<HealthCheck>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var usernameProtector = dataProtectionProvider.CreateProtector("Wolai.UnifiCredentials.Username.v1");
        var passwordProtector = dataProtectionProvider.CreateProtector("Wolai.UnifiCredentials.Password.v1");

        modelBuilder.Entity<UnifiCredentials>(entity =>
        {
            // A constant, unique value enforces one record, including concurrent inserts.
            entity.Property<bool>("IsSingleton").HasDefaultValue(true).HasSentinel(false);
            entity.HasIndex("IsSingleton").IsUnique();
            entity.ToTable(table => table.HasCheckConstraint(
                "CK_UnifiCredentials_Singleton", "\"IsSingleton\" = TRUE"));
            entity.Property(x => x.Username).HasConversion(new ValueConverter<string, string>(
                value => usernameProtector.Protect(value),
                value => usernameProtector.Unprotect(value)));
            entity.Property(x => x.Password).HasConversion(new ValueConverter<string, string>(
                value => passwordProtector.Protect(value),
                value => passwordProtector.Unprotect(value)));
        });

        modelBuilder.Entity<Model>(entity =>
        {
            entity.HasOne(x => x.Machine)
                .WithMany(x => x.Models)
                .HasForeignKey(x => x.MachineId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VirtualModel>(entity =>
        {
            entity.HasIndex(x => x.Name).IsUnique();
            entity.HasMany(x => x.Targets).WithOne(x => x.VirtualModel)
                .HasForeignKey(x => x.VirtualModelId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<VirtualModelTarget>(entity =>
        {
            entity.HasKey(x => new { x.VirtualModelId, x.ModelId });
            // A routed backend cannot be deleted until its proxy mappings are removed.
            entity.HasOne(x => x.Model).WithMany().HasForeignKey(x => x.ModelId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<HealthCheck>(entity =>
        {
            entity.Property(x => x.Type).HasConversion<string>().HasMaxLength(10);
            entity.HasOne(x => x.Machine)
                .WithMany(x => x.HealthChecks)
                .HasForeignKey(x => x.MachineId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateEntities();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ValidateEntities();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ValidateEntities()
    {
        foreach (var entry in ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
        {
            Validator.ValidateObject(entry.Entity, new ValidationContext(entry.Entity), validateAllProperties: true);
        }
    }
}
