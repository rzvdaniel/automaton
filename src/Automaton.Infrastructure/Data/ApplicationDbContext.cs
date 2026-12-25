using Automaton.Api.Authentication;
using Automaton.Api.Entities;
using Automaton.Api.Enums;
using Automaton.Api.Models;
using Automaton.Core.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Text.Json;

namespace Automaton.Api.Data
{
    public partial class ApplicationDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid, IdentityUserClaim<Guid>, ApplicationUserRole, IdentityUserLogin<Guid>, IdentityRoleClaim<Guid>, IdentityUserToken<Guid>>, IDataContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }

        private IDbContextTransaction? _transaction;

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            // No-op, configuration is handled by DI
        }

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            if (Database.IsNpgsql()) PostgreSqlModelConfiguration.ConfigureConventions(configurationBuilder);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            CoreModelConfiguration.Apply(modelBuilder);
            RunnerModelConfiguration.Apply(modelBuilder);
            RunnerStorageModelConfiguration.Apply(modelBuilder);
            SchedulingModelConfiguration.Apply(modelBuilder);
            ApplicationModelConfiguration.Apply(modelBuilder);
            IdentityAiModelConfiguration.Apply(modelBuilder);
            ProjectModelConfiguration.Apply(modelBuilder);
            ChatOrganizationModelConfiguration.Apply(modelBuilder);
            TwoFactorModelConfiguration.Apply(modelBuilder);
            CompanySignInModelConfiguration.Apply(modelBuilder);
            modelBuilder.Entity<AppPermissionApproval>()
                .HasIndex(approval => new { approval.AppId, approval.Permission }).IsUnique();
            modelBuilder.Entity<AppPermissionApproval>()
                .HasIndex(approval => approval.TokenHash).IsUnique();
            modelBuilder.Entity<AppPermissionApproval>()
                .HasOne<WebApp>().WithMany().HasForeignKey(approval => approval.AppId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<AppPermissionApproval>()
                .Property(approval => approval.Status).HasDefaultValue(AppPermissionStatuses.Pending);
            modelBuilder.Entity<AppSettingValue>()
                .HasIndex(setting => new { setting.AppId, setting.Name }).IsUnique();
            modelBuilder.Entity<AppSettingValue>()
                .HasOne<WebApp>().WithMany().HasForeignKey(setting => setting.AppId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<ServerCleanupSettings>().Property(item => item.Id).ValueGeneratedNever();
            modelBuilder.Entity<ServerCleanupRun>().HasIndex(run => run.StartedAtUtc);
            modelBuilder.Entity<AppRunnerPermission>().HasIndex(grant => new { grant.AppId, grant.RunnerId, grant.Permission }).IsUnique();
            modelBuilder.Entity<AppRunnerPermission>().HasOne<WebApp>().WithMany().HasForeignKey(grant => grant.AppId).OnDelete(DeleteBehavior.Cascade);
            modelBuilder.Entity<AppRunnerPermission>().HasOne<Runner>().WithMany().HasForeignKey(grant => grant.RunnerId).OnDelete(DeleteBehavior.Cascade);
            if (Database.IsNpgsql()) PostgreSqlModelConfiguration.Apply(modelBuilder);
        }

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            PrepareDeploymentTargets();
            var changesAccess = ChangesRuntimeAccess();
            using var admission = OpenRunnerAssignmentAdmission();
            var result = base.SaveChanges(acceptAllChangesOnSuccess);
            admission?.Commit();
            if (changesAccess) RuntimeAccessVersion.Bump();
            return result;
        }

        public override async Task<int> SaveChangesAsync(
            bool acceptAllChangesOnSuccess,
            CancellationToken cancellationToken = default)
        {
            await PrepareDeploymentTargetsAsync(cancellationToken);
            var changesAccess = ChangesRuntimeAccess();
            await using var admission = await OpenRunnerAssignmentAdmissionAsync(cancellationToken);
            var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (admission is not null) await admission.CommitAsync(cancellationToken);
            if (changesAccess) RuntimeAccessVersion.Bump();
            return result;
        }

        // Who may open an app's address is reused briefly by the proxy's sign-in check; a change to any of these ends that reuse.
        private static readonly HashSet<string> RuntimeAccessEntities = new(StringComparer.Ordinal)
        {
            nameof(WebApp), nameof(WebAppUser), nameof(AppShare), nameof(Project), nameof(ProjectMember), nameof(ProjectApp),
            nameof(OrganizationAppAssignment), nameof(OrganizationMember), nameof(Organization),
            nameof(ApplicationUserRole), nameof(ApplicationRole), nameof(ApplicationUser)
        };

        private bool ChangesRuntimeAccess()
            => ChangeTracker.Entries().Any(entry =>
                entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && RuntimeAccessEntities.Contains(entry.Metadata.ClrType.Name));

        private void PrepareDeploymentTargets()
        {
            foreach (var appEntry in ChangeTracker.Entries<WebApp>()
                         .Where(entry => entry.State == EntityState.Added))
            {
                var app = appEntry.Entity;
                if (!app.DeploymentTargets.Any(target => target.IsDefault))
                {
                    app.DeploymentTargets.Add(AppDeploymentTarget.CreateLive(app.Id));
                }
            }

            foreach (var targetEntry in ChangeTracker.Entries<AppDeploymentTarget>()
                         .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                targetEntry.Entity.SynchronizeDefaultConstraint();
            }

            ValidateDefaultTargetCounts();
        }

        private async Task PrepareDeploymentTargetsAsync(CancellationToken cancellationToken)
        {
            foreach (var appEntry in ChangeTracker.Entries<WebApp>()
                         .Where(entry => entry.State == EntityState.Added))
            {
                var app = appEntry.Entity;
                if (!app.DeploymentTargets.Any(target => target.IsDefault))
                {
                    app.DeploymentTargets.Add(AppDeploymentTarget.CreateLive(app.Id));
                }
            }

            foreach (var targetEntry in ChangeTracker.Entries<AppDeploymentTarget>()
                         .Where(entry => entry.State is EntityState.Added or EntityState.Modified))
            {
                targetEntry.Entity.SynchronizeDefaultConstraint();
            }

            await ValidateDefaultTargetCountsAsync(cancellationToken);
        }

        private void ValidateDefaultTargetCounts()
        {
            var targetEntries = ChangeTracker.Entries<AppDeploymentTarget>()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .ToArray();

            foreach (var appId in targetEntries.Select(entry => entry.Entity.WebAppId).Distinct())
            {
                ValidateAppDefaultTargetCount(appId, targetEntries);
            }
        }

        private void ValidateAppDefaultTargetCount(
            Guid appId,
            IReadOnlyCollection<EntityEntry<AppDeploymentTarget>> targetEntries)
        {
            if (IsAppBeingDeleted(appId))
                return;

            var defaultCount = AppDeploymentTargets
                .AsNoTracking()
                .Count(target => target.WebAppId == appId && target.IsDefault);
            foreach (var entry in targetEntries.Where(entry => entry.Entity.WebAppId == appId))
                defaultCount += GetDefaultTargetChange(entry);

            EnsureExactlyOneDefaultTarget(defaultCount);
        }

        private async Task ValidateDefaultTargetCountsAsync(CancellationToken cancellationToken)
        {
            var targetEntries = ChangeTracker.Entries<AppDeploymentTarget>()
                .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .ToArray();

            foreach (var appId in targetEntries.Select(entry => entry.Entity.WebAppId).Distinct())
            {
                await ValidateAppDefaultTargetCountAsync(appId, targetEntries, cancellationToken);
            }
        }

        private async Task ValidateAppDefaultTargetCountAsync(
            Guid appId,
            IReadOnlyCollection<EntityEntry<AppDeploymentTarget>> targetEntries,
            CancellationToken cancellationToken)
        {
            if (IsAppBeingDeleted(appId))
                return;

            var defaultCount = await AppDeploymentTargets
                .AsNoTracking()
                .CountAsync(
                    target => target.WebAppId == appId && target.IsDefault,
                    cancellationToken);
            foreach (var entry in targetEntries.Where(entry => entry.Entity.WebAppId == appId))
                defaultCount += GetDefaultTargetChange(entry);

            EnsureExactlyOneDefaultTarget(defaultCount);
        }

        private bool IsAppBeingDeleted(Guid appId) => ChangeTracker.Entries<WebApp>().Any(entry =>
            entry.Entity.Id == appId && entry.State == EntityState.Deleted);

        private static int GetDefaultTargetChange(EntityEntry<AppDeploymentTarget> entry)
        {
            var wasDefault = entry.State != EntityState.Added &&
                             entry.OriginalValues.GetValue<bool>(nameof(AppDeploymentTarget.IsDefault));
            var isDefault = entry.State != EntityState.Deleted && entry.Entity.IsDefault;
            return (isDefault ? 1 : 0) - (wasDefault ? 1 : 0);
        }

        private static void EnsureExactlyOneDefaultTarget(int defaultCount)
        {
            if (defaultCount != 1)
                throw new InvalidOperationException(
                    "Every App must have exactly one primary deployment target.");
        }

        public void BeginTransaction()
        {
            _transaction = Database.BeginTransaction();
        }

        public int Commit()
        {
            var transaction = _transaction
                ?? throw new InvalidOperationException("A transaction must be started before it can be committed.");
            try
            {
                var saveChanges = SaveChanges();
                transaction.Commit();
                return saveChanges;
            }
            finally
            {
                transaction.Dispose();
                _transaction = null;
            }
        }

        public void Rollback()
        {
            var transaction = _transaction
                ?? throw new InvalidOperationException("A transaction must be started before it can be rolled back.");
            try
            {
                transaction.Rollback();
            }
            finally
            {
                transaction.Dispose();
                _transaction = null;
            }
        }

        public async Task<int> CommitAsync()
        {
            var transaction = _transaction
                ?? throw new InvalidOperationException("A transaction must be started before it can be committed.");
            try
            {
                var saveChanges = await SaveChangesAsync();
                await transaction.CommitAsync();
                return saveChanges;
            }
            finally
            {
                await transaction.DisposeAsync();
                _transaction = null;
            }
        }
    }
}
