# ADR 0001: Two-factor sign-in

Status: proposed, 6 December 2026. Part of #1720 (steps 1 and 2 of 4; passkeys and company login stay there).

## Context

Local accounts sign in with a password. `POST api/Account` (`AccountController.LoginUser`) sends `SignInUserQuery` through MediatR to `SignInUserQueryHandler`, which checks the password with `SignInManager.CheckPasswordSignInAsync(lockoutOnFailure: true)` and calls `AuthTokenService.IssueForUserAsync`. GitHub sign-in (`GitHubAuthController`) calls the same method. These are the only two callers, so every browser session starts there. CLI sign-in (`CliAuthorizationController`) and MCP OAuth (`McpOAuthController`) approve a request from a signed-in Studio session, and API keys and app tokens are separate credentials.

The server uses ASP.NET Identity (`AddIdentity<ApplicationUser, ApplicationRole>`, lockout options from `ConfigurationService`). Sessions are our own JWT plus a refresh token, not the Identity cookie, so `SignInManager.TwoFactorSignInAsync` does not apply. `ApplicationUser` already has Identity's `TwoFactorEnabled` column; nothing uses it.

A solo owner who loses a phone must still be able to get back in, and a small server has no mail server to fall back on.

## Decision

1. **Authenticator-app codes (TOTP, RFC 6238), optional per user.** Passkeys and company login come later and plug into the same seam.
2. **One place issues sessions.** A new `SignInCompletionService` is the only caller of `AuthTokenService.IssueForUserAsync`. Both first factors (password, GitHub) call `CompleteAsync(user, firstFactor)`. It returns either a session or a challenge. A unit test fails if any other class calls `IssueForUserAsync`.
3. **Two-step login.** When the user has two-factor, `POST api/Account` returns `200 { twoFactorRequired: true, challenge, methods }` instead of a token. `POST api/Account/two-factor` takes the challenge and a code and returns the session. Users without two-factor see no change.
4. **The challenge is a signed, time-limited token** (Data Protection `ITimeLimitedDataProtector`, 5 minutes) holding the user id and a purpose. It grants no access to anything except the second step (or enrolment, for the administrator rule).
5. **Wrong codes share the password lockout.** A wrong code calls `UserManager.AccessFailedAsync`, so five wrong passwords or codes lock the account as today. The endpoint also gets its own rate limit policy.
6. **Our own TOTP secret and recovery code storage, not Identity's token tables.** Identity keeps the authenticator key and recovery codes as plain text in `AspNetUserTokens` and has no replay guard. We store the secret encrypted with Data Protection (the keys are on the server filesystem and in every backup, so a database copy alone does not expose it), store recovery codes as hashes, and remember the last accepted time step so a code works once. `ApplicationUser.TwoFactorEnabled` stays the on/off switch.
7. **Second factors are strategies.** `ISecondFactorMethod` has two implementations now (`TotpSecondFactor`, `RecoveryCodeSecondFactor`). A passkey is a third class and a new `kind` string; the challenge response lists the kinds available to the user. First factors stay an enum (`FirstFactor.Password`, `GitHub`), because there is no second implementation of a first factor to justify an interface.
8. **Administrator requirement** is a server setting (`Security.RequireTwoFactorForAdministrators`, off by default). `TwoFactorPolicy.RequiresEnrolment(user)` is read by `SignInCompletionService`; an administrator without two-factor receives an enrol-only challenge. Turning the setting on requires the acting administrator to be enrolled.
9. **Reset has two entry points and no shared secret.** An administrator resets another user's two-factor from Studio (`TwoFactorResetService`, audited, not self-service). The server owner resets it from the host with `docker/install/reset-two-factor.sh <email>`, which deletes the user's rows, clears `TwoFactorEnabled` and revokes their refresh tokens through SQL, as `restore.sh` already uses `psql`. Both revoke refresh tokens.
10. **GitHub sign-in skips our second factor.** GitHub has its own. The login screen and the docs say so.

## Where the code goes

| Piece | Project and folder | Why there |
|---|---|---|
| `UserTotpCredential`, `UserRecoveryCode` entities and the EF migration | `Automaton.Infrastructure/Entities`, `Migrations` | Entities live there (`ApplicationUser` too). The migration only adds tables. |
| `ISecondFactorMethod`, `SecondFactorResult`, `FirstFactor` | `Automaton.Api/Services/TwoFactor/` | One folder for the feature, next to `AuthTokenService`. |
| `SignInCompletionService`, `SignInChallengeService`, `TwoFactorPolicy` | same folder | Sign-in is API behaviour; the Worker never signs anyone in. |
| `TotpSecondFactor`, `RecoveryCodeSecondFactor`, `TotpAlgorithm` (RFC 6238 over `HMACSHA1`, no new dependency) | same folder | `TotpAlgorithm` is a pure static class so tests can use the RFC vectors. |
| `TwoFactorEnrolmentService` (start, confirm, regenerate codes, disable), `TwoFactorResetService` | same folder | One owner of each use case; controllers stay thin. |
| `SignInUserQueryHandler` returns `SignInResult` (session or challenge) | `Automaton.Api/Application/Queries/Handlers` | The existing MediatR path; the handler only decides, it does not issue. |
| `TwoFactorController` (`api/Account/two-factor`, `api/Account/two-factor/enrol`) and an admin reset action | `Automaton.Api/Controllers` | Same style as `AccountController`; `[EnableRateLimiting]` on the code endpoint. |
| Audit event types `TwoFactorEnabled`, `TwoFactorDisabled`, `TwoFactorReset`, `RecoveryCodeUsed`, `TwoFactorFailed` | `Constants/AuditEventTypes.cs` | Existing audit pipeline (`IAuditEventService`). |
| Studio: `TwoFactorChallengeView.vue`, a Two-factor section in account settings, `twoFactorRequired` handling in `auth.store.ts` and `auth.service.ts` | `automaton-studio-vue/src/features/auth` | Existing feature folder. |

```mermaid
sequenceDiagram
    participant U as Studio
    participant A as AccountController
    participant H as SignInUserQueryHandler
    participant S as SignInCompletionService
    participant T as AuthTokenService
    U->>A: email and password
    A->>H: SignInUserQuery
    H->>S: CompleteAsync(user, Password)
    alt no two-factor
        S->>T: IssueForUserAsync
        T-->>U: session
    else two-factor on
        S-->>U: challenge and methods
        U->>A: challenge and code
        A->>S: VerifyAsync(challenge, kind, code)
        S->>T: IssueForUserAsync
        T-->>U: session
    end
```

## Rules for the implementation

- Complexity below 15 per method (`CA1502` is a build error); split `SignInCompletionService.CompleteAsync` by outcome, not into trivial helpers.
- No secret, code, challenge or recovery code in logs, audit metadata, exceptions or error bodies. Recovery codes are shown once at enrolment and after regeneration.
- Compare codes in constant time; accept the current time step and one step either side; reject a step already used.
- A test fails when anything but `SignInCompletionService` calls `IssueForUserAsync`, and when a controller reads a secret entity directly.
- RFC 6238 test vectors cover `TotpAlgorithm`. Tests cover each outcome: no two-factor, challenge, right code, wrong code, replayed code, recovery code once, expired challenge, locked account, enrol-only challenge.
- Enrolment is two steps: the secret is created in a pending state and `TwoFactorEnabled` becomes true only after the user enters a valid code. Recovery codes are shown once, and enrolment is not complete until the user confirms they saved them (the same pattern as the backup key paste-back, #2245).

## Alternatives rejected

| Option | Why not |
|---|---|
| Identity's `AuthenticatorTokenProvider` and its recovery codes | Plain secret in the database, no replay protection, recovery codes not hashed. |
| `SignInManager.TwoFactorSignInAsync` and the two-factor cookie | We issue our own JWT and refresh token, not the Identity cookie. |
| A third-party OTP library | The algorithm is about 30 lines over the standard library with published test vectors; a new dependency adds supply chain surface to the sign-in path. |
| Email or SMS codes | Weaker, and a small server often has no SMTP. |
| Making two-factor mandatory | Locks out existing owners on upgrade. The administrator requirement is a setting, off by default. |

## Consequences

- The login response has two shapes for a user with two-factor. Studio is the only client that signs in with a password; an older cached Studio build would show an error for such a user until it reloads.
- Losing the phone and the recovery codes needs the host reset or another administrator. That is deliberate, and the setup flow and docs say so.
- A new migration adds two tables and nothing else; `restore.sh` and the restore check cover them as part of the database.
- Passkeys add one `ISecondFactorMethod` and one enrolment screen. Company login adds a `FirstFactor` value and a rule for whether the provider's own two-factor counts.
