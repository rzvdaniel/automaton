using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Automaton.Api.Tests;

/// <summary>A small OpenID Connect provider (discovery, authorize, token, keys) for tests; an in-process stand-in for Entra.</summary>
internal sealed class TestOidcProvider : IDisposable
{
    public const string Origin = "http://oidc.test";

    private readonly RSA rsa = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, (string Nonce, string Tenant, string ClientId, bool Consent)> codes = new();
    private IHost host = null!;

    public string ExpectedSecret { get; set; } = "provider-secret";
    public string? TenantClaim { get; set; }
    public string? StateOverride { get; set; }
    public string? NonceOverride { get; set; }
    public string Oid { get; set; } = "object-1";
    public string Subject { get; set; } = "subject-1";
    public string? Email { get; set; } = "person@example.test";
    public string? EmailVerified { get; set; } = "true";
    public string? Account { get; set; } = "0";
    public bool IssueRefreshToken { get; set; } = true;
    public bool RefreshTokenNeedsConsent { get; set; }
    public string RefreshAnswer { get; set; } = "ok";
    public int RefreshRequests { get; private set; }
    public bool Down { get; set; }
    public bool TokenDown { get; set; }
    public string AuthorityTemplate => Origin + "/{tenant}/v2.0";

    public HttpMessageHandler Handler => host.GetTestServer().CreateHandler();

    public HttpClient Client => host.GetTestClient();

    public static async Task<TestOidcProvider> StartAsync()
    {
        var provider = new TestOidcProvider();
        provider.host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.Configure(app => app.Run(provider.HandleAsync));
        }).StartAsync();
        return provider;
    }

    private async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (Down || (TokenDown && path.EndsWith("/token")))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        var tenant = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (path.EndsWith("/.well-known/openid-configuration")) await WriteJson(context, Metadata(tenant));
        else if (path.EndsWith("/keys")) await WriteJson(context, new { keys = new[] { JsonWebKeyConverter.ConvertFromRSASecurityKey(Key) } });
        else if (path.EndsWith("/authorize")) Authorize(context, tenant);
        else if (path.EndsWith("/token")) await IssueTokenAsync(context);
        else context.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    private RsaSecurityKey Key => new(rsa) { KeyId = "test-key" };

    private static string Issuer(string tenant) => $"{Origin}/{tenant}/v2.0";

    private object Metadata(string tenant) => new
    {
        issuer = Issuer(tenant),
        authorization_endpoint = $"{Issuer(tenant)}/authorize",
        token_endpoint = $"{Issuer(tenant)}/token",
        jwks_uri = $"{Issuer(tenant)}/keys",
        response_types_supported = new[] { "code" },
        subject_types_supported = new[] { "public" },
        id_token_signing_alg_values_supported = new[] { "RS256" }
    };

    private void Authorize(HttpContext context, string tenant)
    {
        var query = context.Request.Query;
        var code = Guid.NewGuid().ToString("N");
        codes[code] = (query["nonce"].ToString(), tenant, query["client_id"].ToString(), query["prompt"] == "consent");
        var state = StateOverride ?? query["state"].ToString();
        context.Response.Redirect($"{query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(state)}");
    }

    private async Task IssueTokenAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync();
        if (form["grant_type"] == "refresh_token")
        {
            await RefreshAsync(context, form["refresh_token"].ToString());
            return;
        }
        if (form["client_secret"] != ExpectedSecret || !codes.TryRemove(form["code"].ToString(), out var issued))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJson(context, new { error = "invalid_client", error_description = "The client secret is wrong." });
            return;
        }
        var withRefresh = IssueRefreshToken && (!RefreshTokenNeedsConsent || issued.Consent);
        await WriteJson(context, new { token_type = "Bearer", access_token = "access", expires_in = 3600, id_token = IdToken((issued.Nonce, issued.Tenant, issued.ClientId)), refresh_token = withRefresh ? "provider-refresh-token" : null });
    }

    private async Task RefreshAsync(HttpContext context, string presented)
    {
        RefreshRequests++;
        if (RefreshAnswer == "down")
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (RefreshAnswer == "temporary")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJson(context, new { error = "temporarily_unavailable", error_description = "AADSTS90033: A transient error has occurred." });
            return;
        }
        if (RefreshAnswer == "interaction_required")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJson(context, new { error = "interaction_required", error_description = "AADSTS50076: Multi-factor authentication is required." });
            return;
        }
        if (RefreshAnswer == "disabled" || presented != "provider-refresh-token")
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJson(context, new { error = "invalid_grant", error_description = "AADSTS50057: The user account is disabled." });
            return;
        }
        await WriteJson(context, new { token_type = "Bearer", access_token = "access", expires_in = 3600, refresh_token = "provider-refresh-token" });
    }

    private string IdToken((string Nonce, string Tenant, string ClientId) issued) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer(issued.Tenant),
            Audience = issued.ClientId,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.RsaSha256),
            Claims = Claims(issued)
        });

    private Dictionary<string, object> Claims((string Nonce, string Tenant, string ClientId) issued)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = Subject,
            ["oid"] = Oid,
            ["tid"] = TenantClaim ?? issued.Tenant,
            ["nonce"] = NonceOverride ?? issued.Nonce
        };
        if (Account is not null) claims["acct"] = Account;
        if (EmailVerified is not null) claims["xms_edov"] = EmailVerified;
        if (Email is not null) claims["email"] = Email;
        return claims;
    }

    private static Task WriteJson(HttpContext context, object value)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(JsonSerializer.Serialize(value));
    }

    public void Dispose()
    {
        host.Dispose();
        rsa.Dispose();
    }
}
