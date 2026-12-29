using Automaton.Api.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Automaton.Api.Services;

/// <summary>The PostgreSQL session lock of the one API that does background work (ADR 0004).</summary>
public sealed class ActiveApiLock(string connectionString, ILogger<ActiveApiLock> logger) : IAsyncDisposable
{
    private const string StateKey = "ActiveApi.State", Working = "working", Idle = "idle";
    private static readonly long Key = PostgresAdvisoryLockKey.From("automaton:active-api");
    private readonly string sessionString = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Pooling = false, Timeout = 5, CommandTimeout = 5
    }.ConnectionString;
    private NpgsqlConnection? connection;

    public bool PreviousStoppedCleanly { get; private set; }

    public async Task<bool> TryAcquireAsync(CancellationToken token)
    {
        await ReleaseAsync(clean: false);
        var session = new NpgsqlConnection(sessionString);
        try
        {
            await session.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", session);
            command.Parameters.AddWithValue("key", Key);
            if (await command.ExecuteScalarAsync(token) is not true) return false;
            PreviousStoppedCleanly = await ReadStateAsync(session, token) is null or Idle;
            await WriteStateAsync(session, Working, token);
            connection = session;
            return true;
        }
        finally
        {
            if (connection != session) await session.DisposeAsync();
        }
    }

    internal static async Task<bool> IsHeldByAnyoneAsync(ApplicationDbContext db, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(PostgresAdvisoryLockKey.HeldInDatabaseSql, (NpgsqlConnection)db.Database.GetDbConnection());
        command.Parameters.AddWithValue("classid", PostgresAdvisoryLockKey.ClassId(Key));
        command.Parameters.AddWithValue("objid", PostgresAdvisoryLockKey.ObjectId(Key));
        return await command.ExecuteScalarAsync(token) is true;
    }

    public async Task<bool> IsHeldAsync(CancellationToken token)
        => await AskAsync(token) || await AskAsync(token);

    private async Task<bool> AskAsync(CancellationToken token)
    {
        if (connection is not { State: System.Data.ConnectionState.Open } session) return false;
        try
        {
            await using var command = new NpgsqlCommand(PostgresAdvisoryLockKey.HeldBySessionSql, session);
            command.Parameters.AddWithValue("classid", PostgresAdvisoryLockKey.ClassId(Key));
            command.Parameters.AddWithValue("objid", PostgresAdvisoryLockKey.ObjectId(Key));
            return await command.ExecuteScalarAsync(token) is true;
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or TimeoutException) { return false; }
    }

    public async Task ReleaseAsync(bool clean)
    {
        if (connection is not { } session) return;
        connection = null;
        try
        {
            if (clean) await WriteStateAsync(session, Idle, CancellationToken.None);
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning(exception, "The end of the background work could not be saved; the next API waits before it starts");
        }
        finally { await session.DisposeAsync(); }
    }

    private static async Task<string?> ReadStateAsync(NpgsqlConnection session, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT \"Value\" FROM \"Settings\" WHERE \"Key\" = @name", session);
        command.Parameters.AddWithValue("name", StateKey);
        return await command.ExecuteScalarAsync(token) as string;
    }

    private static async Task WriteStateAsync(NpgsqlConnection session, string state, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO "Settings" ("Key", "Value", "UpdatedAt", "Description") VALUES (@name, @state, now(), 'Whether an API does the background work.')
            ON CONFLICT ("Key") DO UPDATE SET "Value" = @state, "UpdatedAt" = now()
            """, session);
        command.Parameters.AddWithValue("name", StateKey);
        command.Parameters.AddWithValue("state", state);
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync(clean: false);
}
