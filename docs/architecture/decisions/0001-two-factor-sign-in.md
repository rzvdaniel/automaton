# ADR 0001: Two-factor sign-in, small and concrete

Status: accepted and built (8 December 2026): released in 0.2.227. Requiring two-factor for administrators was dropped (#2265). Revised 7 December 2026 (first version 6 December; two independent reviews changed it, see Revision). Part of #1720. First release: authenticator code and recovery codes only. Company login (OIDC) is the second step and stays in #1720.

## Context

- Password sign-in: `AccountController.LoginUser` sends `SignInUserQuery` through MediatR to `SignInUserQueryHandler`, which calls `SignInManager.CheckPasswordSignInAsync(lockoutOnFailure: true)` and then `AuthTokenService.IssueForUserAsync`. GitHub sign-in was removed in #2272, so no other path issues a session. This context describes the code before the module.
- Sessions are our JWT plus refresh token, not the Identity cookie, so `TwoFactorSignInAsync` does not apply. `ApplicationUser.TwoFactorEnabled` exists, nothing uses it, and it stays unused: our own table is the source of truth.
- `Automaton.Identity` is referenced by Api and Worker and cannot reference Api. `AuthTokenService`, `JsonWebToken`, `IAuditEventService` and the existing `ISecretProtector` (Data Protection) are in Api. Entities and migrations live in `Automaton.Infrastructure`.
- Installs already persist Data Protection keys (`DataProtection__KeysPath`, a volume) and the readiness check reports "Persistent keys" when missing; GitHub tokens and MCP login already depend on them.
- MediatR is being removed. New code does not use it.

## Decision

One self-contained module in `Automaton.Identity/TwoFactor`: small concrete classes, with a port only where the code crosses a real boundary. Domain logic does not depend on ASP.NET, JWT or HTTP.

```mermaid
flowchart LR
    PW[Password login] --> V[SecondFactorVerifier]
    CT[TwoFactorController] --> V
    CT --> E[TwoFactorEnrolment]
    CT --> R[TwoFactorReset]
    CLI[Host reset command] --> R
    V --> DB[(Entities in Infrastructure)]
    E --> DB
    R --> DB
    V -.port.-> S[ISessionIssuer]
    V -.port.-> A[ITwoFactorAudit]
    E -.port.-> P[ITwoFactorSecretProtector]
```

### Classes (Identity, concrete)

| Class | Does |
|---|---|
| `TotpAlgorithm` | RFC 6238 over `HMACSHA1`, static, tested with the RFC vectors. No dependency. |
| `TwoFactorEnrolment` | Start (new secret, pending), confirm (valid code activates it and returns the recovery codes once), regenerate codes, disable. Disable and regenerate need a current code. |
| `SecondFactorVerifier` | Takes a challenge and a code or recovery code, returns a session grant or a refusal. |
| `LoginChallenges` | Issues and consumes challenges (below). |
| `TwoFactorReset` | Clears a user's two-factor and revokes their sessions. One method, two callers. |
| `TwoFactorOptions` | Code window, challenge lifetime, attempt limits, recovery code count, issuer name. |

Internal helpers `CodeChecker` and `RecoveryCodes` hold the code check and recovery code handling.

Registered by `AddAutomatonTwoFactor()` in the **API only**; the Worker does not register it (its Data Protection application name differs and it never signs users in).

### Ports (the real boundaries)

| Port | Adapter | Why a port |
|---|---|---|
| `ISessionIssuer` (issue a session for a user, revoke a user's refresh tokens, optionally keeping the current one) | `AuthTokenSessionIssuer` in Api over `AuthTokenService`; also does the "last sign-in" update (`UsersService.MarkSuccessfulLoginAsync`). The password path no longer calls it itself, and never when it returns a challenge. | `AuthTokenService` is in Api |
| `ITwoFactorAudit` | adapter in Api over `IAuditEventService` | `IAuditEventService` is in Api |
| `ITwoFactorSecretProtector` (defined in Identity; named so it does not clash with the Api `ISecretProtector`) | adapter in Api over the existing Data Protection helper, with the purpose string `Automaton.TwoFactor.Secret` (keys use application name `Automaton.Api`) | the helper is in Api |

Everything else (database, time via `TimeProvider`, `UserManager`) is used directly. There is no database port: the conditional updates are part of the rules. Entities and the context are in `Automaton.Infrastructure`, under the namespaces `Automaton.Api.Entities` and `Automaton.Api.Data`.

### Data (Infrastructure, additive migration)

- `UserTwoFactor`: user id, state (`Pending`, `Enabled`), protected secret, last accepted time step, failed attempts, delay until.
- `TwoFactorRecoveryCode`: user id, SHA-256 of a code with at least 128 bits of randomness, used at.
- `LoginChallenge`: SHA-256 of a random 256-bit token, user id, expiry (5 minutes), attempts, consumed at.

### Contracts

- The login response has `status`: `signedIn` (the token, exactly as now, for users without two-factor) or `challenge` (a `challenge` token and `methods`: `totp`, `recoverycode`). Shapes go in the OpenAPI spec the install check reads.
- `POST api/Account/two-factor` takes `{ challenge, kind, code }`. Enrolment, disable and regenerate live under `api/Account/two-factor/...`; administrator reset is `api/Admin/users/{id}/two-factor/reset`.
- The 429 and refusal bodies never say which part was wrong beyond "code not accepted".

## Rules

- **Own failure counter.** Wrong codes count against `UserTwoFactor`, not the password lockout. A correct password never clears it, so having the password does not allow unlimited code guessing. Five wrong codes on one challenge consume it. Further failures add a short, increasing delay instead of a hard lock, and a valid recovery code is still accepted during the delay, so someone with only the password cannot lock the real user out. The delay is checked again in the second step.
- **Single-use challenges.** A challenge is a random token stored hashed. Verification consumes it with one conditional update (`consumed at` still null and not expired), so a stolen or replayed token cannot mint a second session. The same update also requires the user's `UserTwoFactor` to still be `Enabled`, so a reset that races with a verification wins; a reset also deletes the user's open challenges, and so do a password reset or change and disabling the user.
- **Replay.** A code is accepted only for a time step greater than the last accepted one, within one step either side of now (phones that run ahead or behind still work). Accepting a step is a conditional update (`last accepted step` still lower), and success means exactly one row changed, so racing requests cannot use one code twice. Confirming enrolment records its step as the last accepted. Using a recovery code is one conditional update (`used at` null); success means exactly one row changed, as in `ApplicationDbContext.RunnerAdmission.cs`.
- **Fail closed.** If the database, the protector or the clock fails, sign-in is refused. If the secret cannot be decrypted (keys lost), the authenticator code is refused and the account is not changed, so recovery codes still work; the failure is audited.
- **Secrets.** Never in logs, audit metadata, exceptions or error bodies. Recovery codes are shown once, at confirmation and after regeneration. Compare in constant time.
- **Enrolment needs a session.** Only a signed-in user can start it. The secret stays pending until a valid code confirms it. `ApplicationUser.TwoFactorEnabled` stays false, so Identity's own behaviour does not change. Requiring two-factor for administrators is not in this release: it needs forced enrolment, which an attacker with only the password could claim.
- **Reset.** An administrator can reset another user (not themselves; a system administrator only when they are one too) and must send their own current code with the request; the reset is audited and revokes the target's refresh tokens. Disabling two-factor also revokes the user's refresh tokens, and enabling it revokes their other ones. The host operator runs `docker/install/reset-two-factor.sh <email>`, which runs `docker compose exec api dotnet Automaton.Api.dll reset-two-factor <email>`. `Program.cs` gets one branch: for those arguments it builds the app without the migrate and initialise steps, resolves `TwoFactorReset`, runs it as the host operator and exits with a status code. There is no watcher and no mounted folder. Access tokens already issued stay valid until they expire, as after a password reset today; this is documented.
- **Rate limits.** ASP.NET rate limiting on the two-factor endpoints, keyed by IP and, once a challenge is resolved, by its user id.
- **Small methods.** Complexity below 15 (`CA1502`). No MediatR.

## Tests

- **Unit, no server:** `TotpAlgorithm` against the RFC vectors; the verifier, enrolment and reset against SQLite in memory (the EF InMemory provider cannot run the conditional updates) and a fake clock. Each outcome: no two-factor, challenge, right code, wrong code, replayed step, recovery code once, expired or reused challenge, locked account, five wrong codes, password login not clearing the counter, a recovery code accepted during the delay, a reset racing a verification, a phone one step ahead, undecryptable secret with recovery code, concurrent use of one code.
- **`Automaton.Architecture.Tests`:** `Automaton.Identity` does not reference `Automaton.Api` (exists). New source-scan tests: files under `TwoFactor` use none of `Microsoft.AspNetCore.Mvc`, `MediatR` or `Automaton.Api` (except the two Infrastructure namespaces above); only `AuthTokenSessionIssuer` calls `IssueForUserAsync`.
- **Release check:** a real install proves enrol, challenge, wrong code, recovery code once, and the host reset (#2266).

## Alternatives rejected

| Option | Why not |
|---|---|
| The first version of this ADR (aggregate, domain events, about 14 interfaces, a folder watcher) | Reviewers found it larger than a first release needs, and it did not remove the real risks. A port is now added only at a boundary. |
| Identity's `AuthenticatorTokenProvider` | Plain secret in `AspNetUserTokens`, no replay guard, recovery codes not hashed. |
| `SignInManager.TwoFactorSignInAsync` and its cookie | We issue our own JWT and refresh token. |
| Email link sign-in without passwords | Still one factor, needs working outgoing mail (a small server may have none), and replaces passwords for every user. It can come later as another way in. |
| Passkeys first | The right long-term answer, but they need a WebAuthn library, browser support and a lost-device path. A later second factor. |
| Services in `Automaton.Api` | Rules would depend on ASP.NET types and could not be reused by a CLI. |
| Email or SMS codes | Weaker, and needs mail. |
| Mandatory two-factor | Locks out existing owners on upgrade. |

## Consequences

- Extra login response shape, only for users with two-factor. A cached older Studio build shows an error for such a user until it reloads.
- Losing the phone and the recovery codes needs another administrator or the host.
- The migration adds three tables, so backups, `restore.sh` and the restore check cover them. The Data Protection key volume must be in every backup, as the readiness check already says.
- Company login (the second step) is a new entry point that verifies the identity with the provider and issues the session through the same port; whether the provider's own two-factor counts as the second factor is decided there. Passkeys would add a second-factor kind next to `totp`. Neither changes the tables above except by adding to them.

## Revision

7 December 2026: replaced the aggregate, domain events, registry, folder watcher and most interfaces with concrete classes and three ports. Added: its own failure counter, single-use stored challenges, a strictly increasing time step, no state change on decrypt failure, step-up for disable and regenerate, reset by an administrator needing their own code, API-only registration, rate limits, and the GitHub bypass as a precondition. Second round: a real host-reset command, delay instead of a lock, one step of skew either side, SQLite for the conditional-update tests, reset winning races. Deferred: forced two-factor for administrators, domain events, passkeys, company login, email link.
