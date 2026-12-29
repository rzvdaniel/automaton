using Npgsql;

namespace Automaton.Api.Services;

/// <summary>The PostgreSQL session lock of the one API that does background work (ADR 0004).</summary>
public sealed class ActiveApiLock(string connectionString) : IAsyncDisposable
{
    private static readonly long Key = PostgresAdvisoryLockKey.From("automaton:active-api");
    private readonly string sessionString = new NpgsqlConnectionStringBuilder(connectionString)
    {
        Pooling = false, Timeout = 5, CommandTimeout = 5
    }.ConnectionString;
    private NpgsqlConnection? connection;

    public async Task<bool> TryAcquireAsync(CancellationToken token)
    {
        await ReleaseAsync();
        var session = new NpgsqlConnection(sessionString);
        try
        {
            await session.OpenAsync(token);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", session);
            command.Parameters.AddWithValue("key", Key);
            if (await command.ExecuteScalarAsync(token) is not true) return false;
            connection = session;
            return true;
        }
        finally
        {
            if (connection != session) await session.DisposeAsync();
        }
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

    public async Task ReleaseAsync()
    {
        if (connection is { } session) await session.DisposeAsync();
        connection = null;
    }

    public async ValueTask DisposeAsync() => await ReleaseAsync();
}
