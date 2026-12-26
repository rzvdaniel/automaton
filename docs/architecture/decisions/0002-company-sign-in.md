# ADR 0002: Company sign-in with OpenID Connect

Status: Accepted (25 December 2026). Part of #1720, built in #2624. The owner approved this record and the mock on #2624.

## Context

- Password sign-in goes through `AccountController` to `PasswordSignInService`, then `AuthTokenService.IssueForUserAsync` (our JWT plus a stored refresh token). Two-factor ([ADR 0001](0001-two-factor-sign-in.md)) sits in between and issues the session through `ISessionIssuer`. No other path issues a session since GitHub sign-in was removed (#2272).
- Sessions are our JWT and refresh token, not the Identity cookie. A refresh token is a row in `RefreshToken`; renewing a session reads it, so one check there reaches every renewal.
- An invitation is an `ApplicationUser` created by `AdminUserProvisioningService.InviteAsync` with registration provider `Invitation` and no password yet. Sign-up is off on purpose and stays off.
- `Automaton.Identity` cannot reference Api; entities live in `Automaton.Infrastructure`. The `ISecretProtector` (Data Protection, key volume already required and backed up) is in Api. MediatR is being removed.

## Decision

One module `Automaton.Identity/CompanySignIn`, registered in the API only, with the same ports pattern as two-factor (`ISessionIssuer`, an audit port, a secret-protector port). It never creates accounts.

```mermaid
sequenceDiagram
    participant B as Browser
    participant A as Automaton API
    participant P as Provider
    B->>A: GET api/Account/company/start
    A-->>B: redirect (code flow, PKCE, state, nonce in a short-lived cookie)
    B->>P: sign in at the company
    P-->>B: redirect with code and state
    B->>A: GET api/Account/company/callback
    A->>P: exchange code (PKCE), get ID token
    A->>A: validate, link or find account, check disabled
    A-->>B: session, or two-factor challenge, or refusal
```

### Decisions

| Question | Decision | Reason | Rejected |
|---|---|---|---|
| Library | `Microsoft.AspNetCore.Authentication.OpenIdConnect` for one fixed scheme, with configuration read from the database at request time (an `IConfigureNamedOptions` that loads the stored settings). It gives discovery, PKCE, state, nonce and ID token validation for both providers. We never use its cookie sign-in as the session: the callback event hands the validated principal to our code, which issues the JWT. | Maintained by Microsoft, already the framework in use, no new dependency. Written once for Entra and Google (both publish OIDC discovery). | A third-party OIDC library (extra dependency and review). Hand-written code flow (we would own the token validation, the riskiest part). SAML (out of scope). |
| Linking | Match in this order: stored provider user ID (`sub` for Google, `tid` plus `oid` for Entra) first; otherwise, only if the ID token has a verified email (`email_verified` true for Google; for Entra `xms_edov` true, requested as an optional claim together with `email`; a missing or false claim is a refusal) equal to an existing account whose email is confirmed or whose invitation is pending, and that account has no provider link yet. A system administrator is never linked by email: they sign in with their password first and link from their account page. The link is then written in one conditional update, which also confirms the email address and ends the invitation. "Must change password" stays set but applies only to sessions started with a password. Later sign-ins use only the stored ID, so a changed or re-used address cannot take over an account. | Closes the known takeover where an attacker creates a provider account with someone else's address. `xms_edov` proves that the company owns the email domain, not who owns the mailbox, so a company administrator could still set someone's address; the rule for system administrators keeps that from reaching the server's own administrators. | Matching by email every time (takeover when the address is reassigned). Creating an account on first sign-in (sign-up is off on purpose). Asking the user for their password to link (the invited person has none). |
| Sessions | Company sign-in stores the link and the time of the last successful check. Each session records whether it started with a password or with the company. Every refresh checks that the user is not disabled in Automaton; for a session started with the company it also checks that the provider still accepts them. Linking a person, and withdrawing a password an administrator had allowed, ends that person's password sessions and open password challenges, except for system administrators. As the general rule, while company sign-in is on, a refresh refuses a password session of a linked person who is neither a system administrator nor allowed the password; this also covers someone who loses the administrator role, or signed in while company sign-in was off. The password sessions that remain never ask the provider. A two-factor `LoginChallenge` carries how the sign-in started into the session it issues; the value is required, with no default in code. The second check uses the provider's token endpoint with the stored refresh token where the provider issues one (`offline_access` for Entra, `access_type=offline` for Google); an `invalid_grant` or `AADSTS` disabled-account answer ends all the user's sessions that started with the company. Without a stored provider refresh token the session is not renewed; when the next sign-in returns no such token and none is stored, the callback sends the browser back once with `prompt=consent`, because Google returns it only with consent. Still none after that is a refusal. Provider unreachable on a refresh: keep the session until its normal expiry, and at most 24 hours past the last successful check, then refuse (configurable, default 24 h). Ending a session also refuses its access tokens on the next request (`StudioSession.RefuseEndedAsync`). | Meets "stops renewing their session" without a new session store. | A webhook or back-channel logout (Entra and Google do not offer it to small tenants reliably). Checking on every request (adds a provider call to every API call). Never re-checking (a disabled account would stay in for the refresh lifetime). |
| Lockout | System administrators always keep password sign-in (and two-factor): the setting that requires company sign-in applies to everyone except them, and it cannot be saved while no system administrator has a password. A provider error or timeout never blocks the password form. The host reset of two-factor (ADR 0001) and a host command `disable-company-sign-in` (same pattern as `reset-two-factor`) switch the provider off. | A broken provider or lost client secret cannot lock the server. | An "emergency link" by email (needs working mail and is an attack path). Requiring company sign-in for administrators too. |
| Password after linking | Linking turns off password sign-in and password reset by email for that person, except for system administrators. An administrator can allow the password again for one person. The password itself is kept, so turning company sign-in off for the server makes it work again; Studio warns about that first. Only an administrator's "Turn off" or the host command counts as off, never an error or a failed test. | Someone who leaves the company cannot come back with an old Automaton password. | Keeping the password unless company sign-in is required for everyone. Deleting the password (turning the feature off would lock people out). |
| Two-factor | Automaton two-factor still applies after company sign-in: a user with it enabled gets the same challenge from the callback, so company sign-in is never a way around it. The provider's own MFA is not counted, because we cannot verify what it did and it varies by tenant policy. | Same rule for every entry point; the safest reading of #2624. | Trusting the `amr` claim (not reliable across providers). Skipping the second step for company users (a lower bar than a password). |
| Data | One new table `CompanySignInSettings` (at most two rows, the working settings and the ones waiting for a test, each with its own protected secret; the waiting row replaces the working one in one transaction when its test passes): provider (`Microsoft` or `Google`), tenant ID or domain, client ID, client secret protected with the Data Protection purpose `Automaton.CompanySignIn.Secret`, "require for everyone" flag, updated by and at, last test result. One new table `UserCompanyLink`: user ID (unique), provider user ID (unique with the provider), tenant or domain, whether the password is allowed (off by default), linked at, last successful check, protected provider refresh token. Additive migration; `RefreshToken` and `LoginChallenge` each get one column for how the sign-in started, with existing rows counted as password; nothing on `ApplicationUser` changes. Both tables are in backup and restore, as is the key volume. | Encrypted at rest with what the install already backs up; separate tables keep the user table untouched and make a clean off switch. | Secret in `appsettings` or environment (not editable in Studio). Columns on `ApplicationUser` (mixes concerns, harder to remove). |

## Rules

- **Checks on every sign-in.** Issuer and `tid` (Entra, the configured tenant, not `common`, and the optional claim `acct` must be 0, so guests are refused) or `hd` and issuer (Google, the configured domain; the `hd` claim, never the email suffix), audience, signature, expiry, nonce, state. Any mismatch is a refusal that names no detail.
- **Refusals** are one generic message to the person ("You cannot sign in with company sign-in. Ask your administrator."), with the exact reason in the audit log: unknown person, other tenant, unverified address, disabled account, already linked to another identity.
- **Secrets** never in logs, audit metadata, exceptions or errors; the settings page shows only that a secret is set and can replace it.
- **Test before use.** New settings are kept apart from the working ones. "Test" sends the administrator through a real sign-in at the provider, which also proves the client secret; it signs nobody in and links nobody. Only a passed test replaces the working settings. A failed one changes nothing and shows the reason.
- **Unlinking.** An administrator can unlink a person, for example when the company recreated their account. It is audited, clears the provider user ID and ends their sessions; the password stays off until the next link or until an administrator allows it. Changing the tenant, domain or provider unlinks everyone the same way, after a warning.
- **Linking from the account page** needs a signed-in session and, where it is on, a two-factor code. The protected state names the user and the session, and the callback refuses any other.
- **Back to Studio.** The callback puts a single-use ticket, valid for one minute, in an HttpOnly cookie and redirects to the sign-in page. Studio exchanges it with a POST for the same answer as a password sign-in: a session or a two-factor challenge. No token or code goes in an address.
- **API keys** do not pass through the provider. They stop when an administrator disables the account in Automaton, not when only the company account is disabled; the security page says so.
- **Rate limits** on start and callback, keyed by IP.
- **Small methods.** Complexity below 15, no MediatR; source-scan tests as in ADR 0001 (no `Microsoft.AspNetCore.Mvc` in the module, only the session issuer issues sessions).

## Tests

Integration tests against a test OIDC provider (container in CI): invited person, unknown person, other tenant, unverified address, wrong state, wrong nonce, disabled account, address reassigned after linking, `xms_edov` missing or false, a guest, a system administrator not linked by email, password sign-in and reset refused after linking and working again when allowed, second link attempt, two-factor user gets a challenge, refresh after the provider disables the user, provider down with and without a recent check, password sessions and open challenges ended by linking and by withdrawing the password, a two-factor user's company session still asks the provider, a linked system administrator with a password session while the provider is down for more than 24 hours, no stored provider refresh token, an invited person and one who must change their password after linking, a failed test that leaves the working settings in use, a wrong client secret, unlinking, a link request finished by another user, a ticket used twice. Playwright on the test server uses the same container.

## Owner's decisions

1. When the provider is down, sessions last up to 24 hours past the last successful check.
2. The provider's own MFA never replaces Automaton two-factor.
3. "Require company sign-in", for everyone except system administrators, is in the first release.
4. Guests of the tenant cannot sign in.
5. Password sign-in is off for a person once they are linked (see Password after linking).
6. The button names the provider ("Sign in with Microsoft"), because a server has one provider.
7. Every trip to the provider sends `prompt=select_account`, so a person on a shared computer always chooses the account; only the second trip that asks for consent sends `prompt=consent` alone.

## Sources

- Microsoft identity platform: [OpenID Connect](https://learn.microsoft.com/entra/identity-platform/v2-protocols-oidc), [ID token claims](https://learn.microsoft.com/entra/identity-platform/id-token-claims-reference), [secure against email-claim account takeover](https://learn.microsoft.com/entra/identity-platform/migrate-off-email-claim-authorization).
- Google: [OpenID Connect](https://developers.google.com/identity/openid-connect/openid-connect) (`sub`, `email_verified`, `hd`).
- ASP.NET Core: [OpenID Connect handler](https://learn.microsoft.com/aspnet/core/security/authentication/social/).
- Microsoft: [optional claims](https://learn.microsoft.com/entra/identity-platform/optional-claims-reference) (`xms_edov`, `acct`).

## Alternatives rejected

See the table. Also: SAML, group-to-role mapping, automatic accounts, sign-in inside installed apps (#1715) and passkeys stay out of #2624.
