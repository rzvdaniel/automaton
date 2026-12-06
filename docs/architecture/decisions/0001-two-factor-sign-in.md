# ADR 0001: Two-factor sign-in as a hexagonal module

Status: proposed, 6 December 2026. Part of #1720 (steps 1 and 2 of 4; passkeys and company login stay there).

## Context

- Password sign-in: `AccountController.LoginUser` sends `SignInUserQuery` through MediatR to `SignInUserQueryHandler`, which checks the password with `SignInManager.CheckPasswordSignInAsync(lockoutOnFailure: true)` and calls `AuthTokenService.IssueForUserAsync`. GitHub sign-in (`GitHubAuthController`) calls the same method. They are the only two callers.
- Sessions are our JWT plus refresh token, not the Identity cookie, so `SignInManager.TwoFactorSignInAsync` does not apply. `ApplicationUser.TwoFactorEnabled` exists and nothing uses it.
- `Automaton.Identity` (user lookup, email confirmation) is referenced by Api and Worker and cannot reference Api. `AuthTokenService`, `JsonWebToken` and `IAuditEventService` are in Api. Entities and migrations live in `Automaton.Infrastructure`.
- MediatR is being removed. New code does not use it.
- More ways to sign in (passkeys, company login) and more ways to recover (email link, an administrator, the host) are planned. A solo owner who loses a phone must still get back in, and a small server may have no mail server.

## Decision

Build two-factor as one self-contained module in `Automaton.Identity/TwoFactor`, shaped as ports and adapters. The core knows nothing about ASP.NET, EF Core, Data Protection, JWT or HTTP. Everything it needs from outside is a port; everything that drives it is an adapter.

```mermaid
flowchart LR
    subgraph Driving adapters
      PW[Password login]
      GH[GitHub callback]
      HTTP[Two-factor controller]
      HOST[Host reset watcher]
    end
    subgraph Core
      F[AuthenticationFlow]
      E[Enrolment]
      R[Reset]
      A[TwoFactorAccount aggregate]
    end
    subgraph Driven adapters
      DB[EF store]
      DP[Data Protection]
      S[Session issuer]
      AU[Audit]
    end
    PW --> F
    GH --> F
    HTTP --> F
    HTTP --> E
    HTTP --> R
    HOST --> R
    F --> A
    E --> A
    R --> A
    A -.ports.-> DB
    A -.ports.-> DP
    F -.ports.-> S
    F -.ports.-> AU
```

### The core

- **Aggregate `TwoFactorAccount`** (one per user) holds the state (`NotEnrolled`, `Pending`, `Enabled`), the protected TOTP secret, the last accepted time step and the recovery codes. It has the behaviour: `BeginEnrolment`, `ConfirmEnrolment`, `Verify`, `UseRecoveryCode`, `Disable`, `Reset`. It returns domain events (`Enabled`, `Disabled`, `Reset`, `RecoveryCodeUsed`, `VerificationFailed`) that the use cases hand to the audit port. Invalid transitions throw a domain exception, so no caller can skip a rule. Value objects: `TotpSecret`, `OneTimeCode`, `RecoveryCode`, `AuthenticationMethod`.
- **Use cases** are small classes behind inbound interfaces, which are the module's contract:
  - `IAuthenticationFlow`: `CompleteAsync(PrimaryAuthentication)` returns a `SignInOutcome` (`SignedIn`, `ChallengeRequired`, `EnrolmentRequired`); `VerifySecondFactorAsync(challenge, SecondFactorProof)` returns the session.
  - `ITwoFactorEnrolment`: start, confirm, regenerate recovery codes, disable.
  - `ITwoFactorReset`: `ResetAsync(ResetRequest)`.
- **Strategies that already have two implementations:**
  - `ISecondFactorMethod` (`kind`, `VerifyAsync`): `TotpSecondFactor`, `RecoveryCodeSecondFactor`. A `SecondFactorRegistry` picks one by `kind` and lists the kinds a user may use. A passkey is a third class.
  - `IResetAuthorizer` (`CanReset(actor, target)`): `AdministratorResetPolicy` (not your own account, administrators only) and `HostOperatorResetPolicy`. Email self-service is a third policy.
- **`TotpAlgorithm`** is a pure static class (RFC 6238 over `HMACSHA1`, no new dependency).
- **Time** uses `TimeProvider`, not a port of our own.

### Ports (what the core needs)

| Port | Adapter | Where |
|---|---|---|
| `ITwoFactorStore` (load and save the aggregate; save checks a version and returns false on conflict) | `EfTwoFactorStore` | Identity |
| `ISecretProtector` | `DataProtectionSecretProtector` (keys are on the server and in every backup) | Identity |
| `IChallengeTokens` (issue, read; 5 minutes, bound to the user and a purpose) | `DataProtectionChallengeTokens` | Identity |
| `IAttemptLimiter` (record a failure, is locked) | `IdentityAttemptLimiter` over `UserManager` lockout, so wrong codes share the password counter | Identity |
| `IUserDirectory` (find by email, is administrator, is deleted) | `IdentityUserDirectory` | Identity |
| `ITwoFactorSettings` (`RequireTwoFactorForAdministrators`) | settings adapter | Identity |
| `ISessionIssuer` (returns a `SessionGrant`) | `AuthTokenSessionIssuer` over `AuthTokenService` | Api |
| `ISessionRevoker` (revoke a user's refresh tokens) | `RefreshTokenSessionRevoker` | Api |
| `IAuthenticationAudit` | `AuditEventAuthenticationAudit` over `IAuditEventService` | Api |

The two Api adapters are the only code outside Identity that the module needs, because the things they wrap live in Api.

### Driving adapters (what calls the core)

| Adapter | Does | Where |
|---|---|---|
| Password login | Checks the password and lockout, then `IAuthenticationFlow.CompleteAsync(Password)`. Replaces the MediatR query and handler, which are deleted. | Api |
| GitHub callback | `CompleteAsync(ExternalProvider("github", satisfiesSecondFactor: true))`, because GitHub has its own two-factor. | Api |
| `TwoFactorController` | HTTP for the second step, enrolment and administrator reset. Thin: maps DTOs to use cases. | Api |
| `HostResetRequestWatcher` | A hosted service that reads a root-only folder mounted into the API container (as the backup key handover is). `docker/install/reset-two-factor.sh <email>` writes a request there; the watcher calls `ITwoFactorReset` as the host operator and writes the result. One code path, audited, no SQL. | Identity (service), script in `docker/install` |

Adding a login method means a new driving adapter that calls `CompleteAsync`. Adding a recovery path means a new `IResetAuthorizer` and a driving adapter that calls `ITwoFactorReset`. Neither touches the aggregate.

### Contracts

- The login response has a stable `status` discriminator: `signedIn` (the token, as today), `challenge` (a `challenge` token and `methods: [{kind}]`) or `enrolmentRequired` (an enrol-only token). Users without two-factor get `signedIn` exactly as now. The shapes are in the OpenAPI spec the install check already reads.
- `POST api/Account/two-factor` takes `{ challenge, kind, code }`. Enrolment and administrator reset are `api/Account/two-factor/...` and `api/Admin/users/{id}/two-factor/reset`.
- Domain events are the module's output contract to the audit port.

### Where it lives

- **`Automaton.Identity/TwoFactor/`** holds the module in four folders: `Domain`, `Application` (use cases, inbound interfaces, ports, strategies), `Adapters` (EF store, Data Protection, Identity lockout, host watcher) and the registration `AddAutomatonTwoFactor()` with `TwoFactorOptions` (code window, challenge lifetime, recovery code count, issuer name).
- **`Automaton.Infrastructure`:** the two persistence records `TwoFactorAccountRecord` and `TwoFactorRecoveryCodeRecord` and an additive migration, because the `DbContext` and migrations live there. The domain aggregate is separate and the EF adapter maps between them.
- **`Automaton.Api`:** the two adapters above, password login, GitHub glue and the controller.
- **`automaton-studio-vue/src/features/auth`:** the challenge screen, a Two-factor section in account settings, `status` handling in `auth.store.ts` and `auth.service.ts`.

## Rules

- **Fail closed.** If the store, the protector or the clock fails, sign-in is refused, never completed without the second factor. A secret that can no longer be decrypted (lost Data Protection keys) puts the account in a "needs reset" state and is audited.
- **Concurrency.** The aggregate has a version. Using a recovery code or accepting a time step saves with the expected version; a conflict means the second request is refused, so a code cannot be used twice by racing requests.
- **Secrets.** Never in logs, audit metadata, exceptions or error bodies. Recovery codes appear once, at enrolment and after regeneration. Codes compare in constant time; the window is the current step and one either side.
- **Enrolment is two steps.** The secret is pending until a valid code confirms it, and enrolment is not complete until the user confirms they saved the recovery codes (the pattern of the backup key check, #2245).
- **Reset and disable revoke refresh tokens** through `ISessionRevoker`.
- **Small classes.** Complexity below 15 per method (`CA1502` is a build error). A new port or strategy needs a second implementation or a hard boundary (Api and Identity, the database, the clock); nothing else gets an interface.
- **No MediatR** in new code.

## Tests

- **Core with no framework:** every use case and the aggregate run against in-memory fakes of the ports. The RFC 6238 vectors cover `TotpAlgorithm`. Each outcome is tested: no two-factor, challenge, right code, wrong code, replayed step, recovery code once, expired challenge, locked account, enrol-only challenge, concurrent use of one code.
- **Adapter contract tests:** one shared test set that any `ITwoFactorStore` must pass, run against the EF adapter and the fake.
- **`Automaton.Architecture.Tests`:** `Automaton.Identity` does not reference `Automaton.Api`; files under `TwoFactor/Domain` and `TwoFactor/Application` import none of `Microsoft.AspNetCore`, `Microsoft.EntityFrameworkCore`, `Microsoft.AspNetCore.DataProtection` or `Automaton.Api`; only `AuthTokenSessionIssuer` calls `IssueForUserAsync`.
- **Release check:** a real fresh install proves enrol, challenge, wrong code, recovery code once, and the host reset (#2266).

## Alternatives rejected

| Option | Why not |
|---|---|
| Identity's `AuthenticatorTokenProvider` and recovery codes | Plain secret in `AspNetUserTokens`, no replay guard, recovery codes not hashed, and it would spread the rules over Identity internals. |
| `SignInManager.TwoFactorSignInAsync` and its cookie | We issue our own JWT and refresh token. |
| Services in `Automaton.Api` next to `AuthTokenService` | Not reusable by the Worker or a CLI, and every rule would depend on ASP.NET types. |
| A new project | One more project and reference for about twenty small types; a folder with architecture tests gives the same boundary. We can promote it later. |
| A third-party OTP library | The algorithm is short and has published vectors; a dependency on the sign-in path adds supply chain surface. |
| Email or SMS codes | Weaker, and a small server often has no SMTP. |
| Mandatory two-factor | Locks out existing owners on upgrade. The administrator requirement is a setting, off by default. |
| Resetting from the host with SQL | Duplicates the rules and skips the audit. The watcher reuses the use case. |

## Consequences

- The login response has an extra shape, but only for users with two-factor. An older cached Studio build shows an error for such a user until it reloads.
- Losing the phone and the recovery codes needs another administrator or the host. That is deliberate, and the setup and the docs say so.
- The migration adds two tables and nothing else, so backups, `restore.sh` and the restore check cover them.
- Passkeys add one `ISecondFactorMethod` and an enrolment screen. Company login adds a driving adapter and decides whether the provider's two-factor counts. An email reset adds an `IResetAuthorizer` and an adapter.
- It is more types than a single service. That is the price of a core that tests without ASP.NET and of paths that can be added without editing the aggregate.
