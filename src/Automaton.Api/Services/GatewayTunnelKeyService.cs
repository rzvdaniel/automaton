using System.Security.Cryptography;
using System.Text;
using Automaton.Api.Data;
using Automaton.Core.Enums;
using Microsoft.EntityFrameworkCore;

namespace Automaton.Api.Services;

public sealed class GatewayTunnelKeyService(ApplicationDbContext db, RunnerTunnelRegistry tunnels)
{
    public async Task<string?> ReportAsync(Guid runnerId, string? gatewayId, string? keyHash, CancellationToken token)
    {
        if (gatewayId is not null && !IsGatewayId(gatewayId)) throw new InvalidOperationException("The gateway's identity is invalid.");
        var runner = await db.Runners.SingleAsync(runner => runner.Id == runnerId, token);
        runner.GatewayId = gatewayId;
        string? key = null;
        if (gatewayId is not null && (runner.GatewayKeyHash is null || !Same(runner.GatewayKeyHash, keyHash)))
        {
            key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            runner.GatewayKeyHash = Hash(key);
        }
        await db.SaveChangesAsync(token);
        if (key is not null) tunnels.CloseGateways(runnerId);
        tunnels.UseGateway(runnerId, gatewayId);
        return key;
    }

    public async Task<(bool Valid, string? CurrentGatewayId)> CheckAsync(Guid runnerId, string? key, CancellationToken token)
    {
        if (string.IsNullOrEmpty(key)) return (false, null);
        var runner = await db.Runners.AsNoTracking().Where(runner => runner.Id == runnerId && runner.ApiKey != null && runner.ApiKey.IsActive
                && (runner.ApiKey.ExpiresAt == null || runner.ApiKey.ExpiresAt > DateTime.UtcNow)
                && runner.Purpose == RunnerPurposes.Managed && runner.ApplicationProfile == RunnerApplicationProfiles.MachineManagement)
            .Select(runner => new { runner.GatewayKeyHash, runner.GatewayId }).SingleOrDefaultAsync(token);
        return runner?.GatewayKeyHash is { } hash && Same(hash, Hash(key)) ? (true, runner.GatewayId) : (false, null);
    }

    internal static bool IsGatewayId(string? id) => id is { Length: 12 } && id.All(char.IsAsciiHexDigitLower);

    internal static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static bool Same(string hash, string? other)
        => other is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hash), Encoding.UTF8.GetBytes(other));
}
