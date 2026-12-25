using Automaton.Api.Entities;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Data;

internal static class CompanySignInModelConfiguration
{
    public static void Apply(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CompanySignInSettings>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.IsWorking).IsUnique();
            entity.Property(e => e.Provider).IsRequired().HasMaxLength(32);
            entity.Property(e => e.TenantOrDomain).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ClientId).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ProtectedClientSecret).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.LastTestError).HasMaxLength(512);
        });

        modelBuilder.Entity<UserCompanyLink>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.Provider).IsRequired().HasMaxLength(32);
            entity.Property(e => e.ProviderUserId).IsRequired().HasMaxLength(256).HasColumnType("character varying(256)");
            entity.Property(e => e.TenantOrDomain).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ProtectedProviderRefreshToken).HasMaxLength(4096);
            entity.HasIndex(e => new { e.Provider, e.ProviderUserId }).IsUnique();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
