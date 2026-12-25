namespace Automaton.Api.Models;

public sealed record CompanySignInSaveRequest(string? Provider, string? TenantOrDomain, string? ClientId, string? ClientSecret)
{
    public override string ToString() => nameof(CompanySignInSaveRequest);
}

public sealed record CompanySignInRequireRequest(bool Require);
public sealed record CompanyPasswordAllowedRequest(bool Allowed);

public sealed record CompanySignInSettingsView(
    string Provider, string TenantOrDomain, string ClientId, bool SecretIsSet, bool RequireForEveryone,
    DateTime UpdatedAt, DateTime? LastTestAt, bool? LastTestPassed, string? LastTestError, int PeopleToUnlink);

public sealed record CompanySignInState(CompanySignInSettingsView? Working, CompanySignInSettingsView? Waiting, string SignInRedirectUrl, string TestRedirectUrl);

public sealed record CompanySignInTestStart(string StartUrl);

public sealed record CompanyLinkRequest(string? Code);

public sealed record CompanyLinkStart(string StartUrl);

public sealed record CompanySignInPublicInfo(bool Enabled, string Provider, bool Required);

public sealed record CompanyLinkOwnStatus(bool Enabled, bool Linked, bool PasswordAllowed);

public sealed record CompanyLinkStatus(bool Linked, bool PasswordAllowed);
