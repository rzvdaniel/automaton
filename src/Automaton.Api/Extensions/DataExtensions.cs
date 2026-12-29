using Automaton.Api.Data;
using Automaton.Api.Services;
using Automaton.Api.Entities;
using Automaton.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Extensions
{
    public static class DataExtensions
    {
        public static async Task<WebApplication> ApplyMigrationsAsync(this WebApplication app, CancellationToken cancellationToken = default)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await MigrateAsync(dbContext, cancellationToken);

            return app;
        }

        internal static async Task MigrateAsync(ApplicationDbContext dbContext, CancellationToken cancellationToken)
        {
            if (!await dbContext.Database.CanConnectAsync(cancellationToken))
            {
                await dbContext.Database.MigrateAsync(cancellationToken);
                return;
            }
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
            try
            {
                var limited = await ActiveApiLock.IsHeldByAnyoneAsync(dbContext, cancellationToken);
                if (limited) await dbContext.Database.ExecuteSqlRawAsync("SET lock_timeout = '5s'; SET statement_timeout = '30s'", cancellationToken);
                await dbContext.Database.MigrateAsync(cancellationToken);
                if (limited) await dbContext.Database.ExecuteSqlRawAsync("RESET lock_timeout; RESET statement_timeout", cancellationToken);
            }
            finally { await dbContext.Database.CloseConnectionAsync(); }
        }
    }
}
