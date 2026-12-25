using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using Automaton.Api.Authentication;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Automaton.Api.Services.Interfaces;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanySessionGuard(
    ApplicationDbContext db,
    CompanyPasswordPolicy passwords,
    CompanySecretProtector protector,
    IOptionsMonitor<OpenIdConnectOptions> providerOptions,
    IOptions<CompanySignInOptions> options,
    IAuditEventService audit,
    TimeProvider time)
{
    private enum ProviderAnswer { Accepted, Rejected, Unreachable }

    public async Task AdmitAsync(RefreshToken session, CancellationToken token)
    {
        if (session.SignInOrigin == SignInOrigin.Password)
        {
            if (await passwords.RefusesPasswordAsync(session.UserId, token)) throw new AuthenticationException("This person signs in with the company account.");
            return;
        }
        await AdmitCompanySessionAsync(session.UserId, token);
    }

    private async Task AdmitCompanySessionAsync(Guid userId, CancellationToken token)
    {
        var link = await db.UserCompanyLinks.FirstOrDefaultAsync(l => l.UserId == userId, token);
        if (link is null || link.IsUnlinked || link.ProtectedProviderRefreshToken is null || !await db.CompanySignInSettings.AnyAsync(x => x.IsWorking, token))
            throw new AuthenticationException("The company sign-in cannot be checked.");

        var answer = await AskProviderAsync(link, token);
        if (answer == ProviderAnswer.Rejected)
        {
            await StudioSession.EndAsync(db, t => t.UserId == userId && t.SignInOrigin == SignInOrigin.Company, token);
            await audit.WriteAsync("CompanySignIn.SessionEnded", "CompanySignIn", userId, "The company no longer accepts this person.",
                new { reason = "provider-rejected" }, "Failure", false, token);
            throw new AuthenticationException("The company no longer accepts this person.");
        }
        if (answer == ProviderAnswer.Unreachable && !WithinOutageLimit(link)) throw new AuthenticationException("The company sign-in could not be checked in time.");
    }

    private bool WithinOutageLimit(UserCompanyLink link) =>
        link.LastCheckedAt is { } checkedAt && time.GetUtcNow().UtcDateTime - checkedAt <= TimeSpan.FromHours(options.Value.OutageHours);

    private async Task<ProviderAnswer> AskProviderAsync(UserCompanyLink link, CancellationToken token)
    {
        try
        {
            var provider = providerOptions.Get(CompanySignInPaths.LoginScheme);
            var configuration = await provider.ConfigurationManager!.GetConfigurationAsync(token);
            using var response = await provider.Backchannel.PostAsync(configuration.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = protector.Unprotect(link.ProtectedProviderRefreshToken!),
                ["client_id"] = provider.ClientId!,
                ["client_secret"] = provider.ClientSecret!
            }), token);
            return await ReadAnswerAsync(response, link, token);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            return ProviderAnswer.Unreachable;
        }
    }

    private async Task<ProviderAnswer> ReadAnswerAsync(HttpResponseMessage response, UserCompanyLink link, CancellationToken token)
    {
        var body = await response.Content.ReadFromJsonAsync<ProviderBody>(token);
        if (response.IsSuccessStatusCode)
        {
            var now = time.GetUtcNow().UtcDateTime;
            link.LastCheckedAt = now;
            if (!string.IsNullOrEmpty(body?.RefreshToken)) link.ProtectedProviderRefreshToken = protector.Protect(body.RefreshToken);
            await db.SaveChangesAsync(token);
            return ProviderAnswer.Accepted;
        }
        var disabled = body?.Error == "invalid_grant" || body?.ErrorDescription?.StartsWith("AADSTS", StringComparison.Ordinal) == true && body.Error != "invalid_client";
        return disabled ? ProviderAnswer.Rejected : ProviderAnswer.Unreachable;
    }

    private sealed record ProviderBody(
        [property: System.Text.Json.Serialization.JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: System.Text.Json.Serialization.JsonPropertyName("error")] string? Error,
        [property: System.Text.Json.Serialization.JsonPropertyName("error_description")] string? ErrorDescription);
}
