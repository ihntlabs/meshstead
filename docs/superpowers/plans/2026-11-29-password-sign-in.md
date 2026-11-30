# Password Sign-in Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** People sign in with a name and password as a first-class way beside passkeys, set through an invite link (which is also an admin's reset), changed in Settings, and shown to admins.

**Architecture:** ASP.NET Identity's password support on the existing `MeshsteadUser` (no new tables): `UserName` holds the chosen sign-in name, `PasswordHash` the hash, Identity's lockout columns the lockout. New Wolverine HTTP routes in `src/Meshstead.Web/Auth` and one in `Admin`, a fixed-window rate limiter on every password route, and Vue changes to the register, sign-in, People and a new Settings page.

**Tech Stack:** .NET 10, ASP.NET Core Identity (EF Core), Wolverine.HTTP, Marten, Vue 3 + shadcn-vue, Vitest, Alba.

**Spec:** `docs/superpowers/specs/2026-11-29-password-sign-in-design.md`

## Global Constraints

- Sign-in name: 3 to 32 characters, `a-z`, `0-9`, `.`, `_`, `-`, starting with a letter or digit, and not exactly 32 hex digits (that
  shape is the unchosen placeholder); stored as typed after lower-casing; unique without regard to case (Identity's `NormalizedUserName` index).
- Password: 10 to 128 characters, any characters, not all whitespace (the common-password title); refused if equal (ignoring case) to the sign-in name or in the shipped common list (compared in lower case). Identity's `RequireDigit/Lowercase/Uppercase/NonAlphanumeric` all false, `RequiredLength` 10, `RequiredUniqueChars` 1.
- Lockout: `MaxFailedAccessAttempts` 5, `DefaultLockoutTimeSpan` 15 minutes, `AllowedForNewUsers` true.
- Security stamp validation interval: 1 minute (`SecurityStampValidatorOptions.ValidationInterval`).
- Rate limit: policy `"password"`, fixed window, 10 permits per minute per client address (`HttpContext.Connection.RemoteIpAddress` after forwarded headers), no queue; a request with no address shares one limited "no-address" partition (fails closed). Over it: 429 with title exactly `Too many tries; wait a minute.`
- Exact titles (problem details):
  - 401 sign-in: `That name and password don't match.` (wrong name, wrong password, locked: the same)
  - 400 name: `A sign-in name is 3 to 32 letters, digits, dots, dashes or underscores, starting with a letter or digit.`
  - 409 name: `That name is taken; try another.`
  - 400 password length: `A password is 10 to 128 characters.`
  - 400 common: `That password is too common; choose another.`
  - 400 same as name: `Your password can't be your sign-in name.`
  - 400 wrong current: `That isn't your current password.`
  - 403 not recent: `Sign in again first, then add a password.`
  - 409 already has one: `You already have a password; change it instead.`
- No password, hash or attempted name in any log, problem detail or event. Sign-in names never appear in `GET /api/people` or anything a member reads about another person.
- A passkey-only login keeps `UserName = PersonId.ToString("N")`; "has a chosen name" means `UserName != PersonId.ToString("N")`.
- Forwarded headers are honored only when `Meshstead:Proxy:KnownProxies` names at least one address; with none, `ForwardedHeaders = None`
  (today an empty list trusts every peer: ASP.NET Core only checks the peer when a list is non-empty). Before deploying, confirm the live
  `.env` names its proxy, or `X-Forwarded-Proto` stops being honored there.
- Pipeline order: `UseForwardedHeaders` → `UseRateLimiter` → `UseAuthentication`. One named policy for all password routes, partitioned by
  address only, so they share one budget. A request with no address goes to one shared `"no-address"` partition with the same limit
  (fails closed); tests give each request an address (`TestAddresses.Next()`).
- Credential writes are one `users.UpdateAsync(user)` carrying `UserName`/`NormalizedUserName`, `PasswordHash`
  (`users.PasswordHasher.HashPassword`), a new `SecurityStamp`, `AccessFailedCount = 0`, `LockoutEnd = null`, `LockoutEnabled = true`:
  all or nothing. A duplicate name (Identity's validator, or the unique index in a race: `DbUpdateException` with Postgres 23505) → 409.
- An invite is claimed before any Identity write: `Invite` gets Marten optimistic concurrency, the claim stores `UsedAt` and commits;
  a concurrency failure → the invite's 403. If the Identity write then fails, the claim is undone (`UsedAt = null`) and the answer is the
  titled 500. The cookie is issued last.
- Every failing password sign-in does the same work: exactly one hash verification (against the dummy hash for an unknown name, a login
  with no hash, or a locked login) and no early return before it. Name over 64 or password over 128 characters: the same 401 without
  hashing (length says nothing about an account).
- "Signed out everywhere else": a new security stamp (old cookies refused within the 1-minute interval) and the person's open chat
  connections aborted (`ConnectionRegistry` keeps each connection's `HubCallerContext`; `AbortPerson(Guid)`), all of them: the
  person's own new session reconnects with its new cookie.
- The passkey sign-in keeps everything `PasskeySignInAsync` does except the lockout check: `CanSignInAsync`, a failed
  `AddOrUpdatePasskeyAsync` refuses (401), and the cookie stays non-persistent as today.
- `PasswordsAllowed.For(HttpContext) => true` is checked first by every password route (404 when false): SSO's later switch.
- Every new route is pinned in `tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs` (`Audiences`).
- Tests proportionate: one or two per rule; credentials paths each get their test. Full suites on APPSVR2 via `remote-test.sh`/`remote-web.sh`.

## Codex round 1 (2026-11-29)

4 blockers, 6 important, 1 minor, all taken: forwarded headers trusted every peer with an empty list (Task 2);
invite redemption atomic and claimed first (Task 3); reset proved on the stamp validator and open chats aborted (Task 3); setup's
first admin gets the chooser (Task 6); one hash on every failing path; lockout uses the system clock; limiter order and a fail-closed
no-address bucket; the passkey route keeps `CanSignInAsync` and its non-persistent cookie; 32-hex names refused, the race's 409,
whitespace passwords; the spec's predicate and Settings rename added; seeded passkey rows.

## Review Focus

1. A name typed with capitals or surrounding spaces at sign-in (`" Jeff.J "`) signs in the person who chose `jeff.j` (trimmed, case-insensitive). Test in Task 2.
2. Someone who has only a passkey and is locked out of passwords (5 wrong guesses by a stranger) still signs in with the passkey. Test in Task 2.
3. A reset link used to set a new password: the old password stops working at once and the security stamp changes. Test in Task 3.
4. An invite link opened by a person who already has a chosen name: the page asks only for the new password, and a `name` sent anyway is ignored. Test in Task 3.
5. A member's `GET /api/people` answer carries no sign-in name or sign-in ways after this change. Test in Task 5.

---

### Task 1: The rules and Identity's settings

**Files:**
- Create: `src/Meshstead.Web/Auth/SignInRules.cs`
- Create: `src/Meshstead.Web/Auth/common-passwords.txt` (embedded resource; the 10,000-line list from SecLists `Passwords/Common-Credentials/10k-most-common.txt`, MIT, with a first comment line naming source and licence; the loader skips `#` lines)
- Modify: `src/Meshstead.Web/Meshstead.Web.csproj` (EmbeddedResource), `src/Meshstead.Web/Auth/IdentitySetup.cs`
- Test: `tests/Meshstead.Web.Tests/Auth/SignInRulesTests.cs`

**Interfaces:**
- Produces, in `SignInRules` (static):
  - `string? NameProblem(string? name)`: null when valid (after trim + lower-case), else the 400 name title.
  - `string Normalize(string name)`: trim, lower-case invariant.
  - `string? PasswordProblem(string? password, string name)`: null or one of the length / common / same-as-name titles.
  - `string Suggest(string displayName)`: lower case, spaces to `.`, other characters outside the name alphabet dropped, cut to 32, leading `.`/`_`/`-` dropped; `""` when nothing is left.
  - `bool HasChosenName(MeshsteadUser user)`.
  - The title constants of Global Constraints as `public const string` (`SignInFailedTitle`, `NameRuleTitle`, `NameTakenTitle`, `PasswordLengthTitle`, `PasswordCommonTitle`, `PasswordIsNameTitle`, `WrongCurrentTitle`, `NotRecentTitle`, `AlreadyHasPasswordTitle`, `TooManyTitle`).

- [ ] **Step 1: Failing tests** `SignInRulesTests`:
  - `a_name_is_3_to_32_of_the_alphabet_starting_with_a_letter_or_digit`: valid `"jeff"`, `"j.j-2_x"`, `"abc"`, 32 chars; invalid `"ab"`, 33 chars, `".jeff"`, `"jeff!"`, `"jé"`, `""`, `null`, and
    `Guid.NewGuid().ToString("N")`.
  - `a_password_is_10_to_128_not_common_not_the_name`: `PasswordProblem("123456789", "jeff")` is the length title; 129 chars length; `"1234567890"` → common; `"Jeff.J1234"` with name `"jeff.j1234"` → same-as-name; ten spaces → common; a 20-char passphrase with spaces → null.
  - `suggest_makes_a_name_from_a_display_name`: `"Amanda Johnson"` → `"amanda.johnson"`; `"Gus!"` → `"gus"`; `"Zoë"` → `"zo"`.
  - `identity_is_configured_as_the_spec_says`: resolve `IOptions<IdentityOptions>` and `IOptions<SecurityStampValidatorOptions>` from the fixture's host: lockout 5 / 15 min / allowed for new users, password rules as Global Constraints, interval 1 minute.
- [ ] **Step 2:** Run `remote-test.sh <wt> tests/Meshstead.Web.Tests --filter-class Meshstead.Web.Tests.Auth.SignInRulesTests`. Expected: build failure (no `SignInRules`).
- [ ] **Step 3:** Implement `SignInRules`; load the list once (lazy `FrozenSet<string>`, ordinal, lower case). In `IdentitySetup.AddMeshsteadIdentity`: the password and lockout options in `AddIdentityCore`'s lambda, and `services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1))`. Confirm `AddSignInManager` registers `ISecurityStampValidator` (it does in .NET 10; if not, register it) and note which in the report.
- [ ] **Step 4:** Same command. Expected: PASS.
- [ ] **Step 5:** Commit `feat(auth): sign-in name and password rules; Identity lockout and stamp settings`.

### Task 2: Password sign-in, the limiter, and passkeys past a lockout

**Files:**
- Create: `src/Meshstead.Web/Auth/PasswordSignIn.cs`, `src/Meshstead.Web/Auth/PasswordRateLimit.cs`
- Modify: `src/Meshstead.Web/Program.cs` (forwarded headers off without known proxies; `AddRateLimiter`; `UseRateLimiter` between
  `UseForwardedHeaders` and `UseAuthentication`), `src/Meshstead.Web/Auth/PasskeySignIn.cs`, `tests/Meshstead.Web.Tests/Api/ForwardedHeadersTests.cs`
- Create: `src/Meshstead.Web/Auth/PasswordsAllowed.cs`, `tests/Meshstead.Web.Tests/TestAddresses.cs` (`IPAddress Next()`, unique per call, 198.18.0.0/15)
- Modify: `tests/Meshstead.Web.Tests/Architecture/EndpointAuthorizationTests.cs`
- Test: `tests/Meshstead.Web.Tests/Api/PasswordSignInTests.cs`

**Interfaces:**
- Consumes: `SignInRules` (Task 1).
- Produces:
  - `POST /api/auth/password/signin`, body `record PasswordSignIn(string? Name, string? Password)`, `[AllowAnonymous]`, `.RequireRateLimiting(PasswordRateLimit.Policy)` (or the attribute `[EnableRateLimiting]`). 204 + cookie (persistent, like the passkey route); 401 problem `SignInFailedTitle` otherwise.
  - `PasswordRateLimit.Policy = "password"`; `PasswordRateLimit.Add(IServiceCollection)`; the rejection writes a 429 problem with `TooManyTitle`.
  - A test helper in the tests project, `PasswordLogins.CreateAsync(MeshsteadFixture f, Guid personId, string name, string password)`, making the login (as the passkey route does) with that name and password through `UserManager`; Tasks 3-5 reuse it.

- [ ] **Step 1: Failing tests** `PasswordSignInTests`:
  - `the_right_name_and_password_sign_in`: login `jeff.j` / a valid password; POST with name `" Jeff.J "` → 204 and a `meshstead.auth=` Set-Cookie (Review Focus 1).
  - `a_wrong_password_and_an_unknown_name_get_the_same_401`: both 401, identical body text, title `SignInFailedTitle`; neither the name nor the password appears in captured logs (`CapturedLogs`).
  - `five_wrong_passwords_lock_the_account`: 5 wrong → the 6th with the right password is 401 and `IsLockedOutAsync` is true with
    `LockoutEnd` about 15 minutes ahead (`UserManager` uses the system clock, not `TimeProvider`); `SetLockoutEndDateAsync(now - 1 s)` →
    the right password 204 and the count is 0.
  - `a_passkey_signs_in_while_the_password_is_locked` (Review Focus 2): lock the user (`SetLockoutEndDateAsync` +1 h), call
    `PasskeySignInEndpoint.Post` directly with a sign-in manager whose `PerformPasskeyAssertionAsync` answers success for that user (the
    `FakeCeremony` pattern in `AuthCallerTests`, with an `HttpContext` set on the accessor so the cookie is issued) → 204 and a
    non-persistent `meshstead.auth` cookie.
  - `the_eleventh_attempt_in_a_minute_from_one_address_is_429`: one address from `TestAddresses.Next()`; 6 wrong sign-ins and 4 bad
    invite registrations (Task 3's route once it exists; until then 10 sign-ins) → 401/403, the 11th sign-in → 429 with `TooManyTitle`; a
    request from another address → 401. A request with no address is limited too (11th → 429).
  - In `ForwardedHeadersTests`: with no known proxies, `X-Forwarded-For` and `X-Forwarded-Proto` are ignored (the remote address and
    scheme are the peer's); the existing known-proxy rows still pass.
  - `the_failing_paths_do_one_hash_each`: with a counting `IPasswordHasher<MeshsteadUser>` decorator registered in a test host scope (or
    the endpoint called directly with it), unknown name, wrong password, locked login and login without a hash each verify exactly once.
  - Pin `POST /api/auth/password/signin` as `Audience.Anonymous`.
- [ ] **Step 2:** Run the class. Expected: FAIL (404 / no type).
- [ ] **Step 3:** Implement. Sign-in, not through `CheckPasswordSignInAsync` (it skips hashing when locked or hashless):
  `users.FindByNameAsync(SignInRules.Normalize(name))`; no user, no hash, or `IsLockedOutAsync` → verify against a dummy hash made once
  (`PasswordHasher` on a throwaway user) → 401. Else `users.CheckPasswordAsync`; false → `AccessFailedAsync` (a concurrency failure there
  is still the 401) → 401; true → `ResetAccessFailedCountAsync`, `signIn.CanSignInAsync`, `signIn.SignInAsync(user, isPersistent: true,
  ...)` → 204. Passkey route: stop using `PasskeySignInAsync`'s lockout check: `PerformPasskeyAssertionAsync`, then `users.AddOrUpdatePasskeyAsync(user, passkey)` (keeps the sign count, as `PasskeySignInAsync` did), then `signIn.SignInAsync(user, isPersistent: <what it is today>)`. Read `SignInManager.PasskeySignInAsync` in the .NET 10 source first and keep every step it does except the lockout check; list them in the report.
- [ ] **Step 4:** Run the class and `AuthWireTests`, `PasskeyEndpointTests`, `AuthCallerTests`, `EndpointAuthorizationTests`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(auth): sign in with a name and password; a per-address limit; passkeys past a password lockout`.

### Task 3: Setting a password through an invite link

**Files:**
- Create: `src/Meshstead.Web/Auth/PasswordRegister.cs`
- Create: `src/Meshstead.Web/Auth/InviteInfo.cs` (`POST /api/auth/invite`)
- Modify: `EndpointAuthorizationTests.cs`
- Test: `tests/Meshstead.Web.Tests/Api/PasswordRegisterTests.cs`

**Interfaces:**
- Consumes: `Invites.GateAsync`, `SignInRules`, `PasswordRateLimit.Policy`, `PasswordLogins.CreateAsync`.
- Modify also: `src/Meshstead.Core/Orgs/Invite.cs` registration (Marten `UseOptimisticConcurrency(true)` for `Invite`, where the
  store is configured), `src/Meshstead.Web/Chat/ConnectionRegistry.cs` (`AbortPerson`).
- Produces:
  - `POST /api/auth/password/register`, body `record CompletePasswordRegistration(string InviteCode, string? Name, string Password)`, anonymous, rate-limited. Gate: `LoadAsync` = `Invites.GateAsync` (403 `Invites.InvalidTitle`). Then: login created if none (`Id = PersonId`, `UserName` hex, as the passkey route); if the login has no chosen name, `Name` is required and checked (400 name / 409 taken); if it has one, `Name` is ignored. Password checked against the (new or existing) name. All rules checked first; then the invite claimed (Global Constraints); then the one `UpdateAsync` (Global Constraints) and
  `person.HasLogin = true`; then `ConnectionRegistry.AbortPerson`; then `SignInAsync(user, true)`; 204. A failed Identity write undoes the
  claim and is a titled 500.
  - `POST /api/auth/invite`, body `{ inviteCode }`, anonymous, gated the same: 200 `record InviteInfo(string DisplayName, bool HasName, string Suggested)` — `Suggested` is `SignInRules.Suggest(DisplayName)` when `HasName` is false, else `""`. The register page uses it to show or hide the name field.

- [ ] **Step 1: Failing tests** `PasswordRegisterTests`:
  - `an_invite_sets_a_name_and_password_and_signs_in`: new person's invite, name `amanda`, valid password → 204 + cookie; then the sign-in route with them → 204; the invite is used and `HasLogin` true.
  - `a_bad_invite_is_refused_before_anything`: used / expired / unknown codes → 403 `Invites.InvalidTitle`; no login created.
  - `the_rules_answer_with_their_titles`: invalid name → 400 name title; a name another login has (case differs) → 409; a short password → 400 length; nothing written in each case (invite still usable).
  - `a_reset_link_replaces_the_password` (Review Focus 3): login with password A; admin's new link (`POST /api/people/{id}/invite` as admin); register with password B → 204; sign-in with A → 401, with B → 204; the security stamp differs from before.
  - `a_person_with_a_name_keeps_it` (Review Focus 4): login `jeff.j` with a password; new link; register with `name = "other"` and a new password → 204; `UserName` still `jeff.j`; `POST /api/auth/invite` answered `HasName = true`.
  - `one_invite_redeems_once`: two registrations with the same invite at once (`Task.WhenAll`) → one 204, one 403; one password set.
  - `a_reset_refuses_the_old_cookie_and_closes_open_chats`: a ticket from a real sign-in (the claims factory's principal for the user)
    passes `SecurityStampValidator.ValidatePrincipalAsync` before the reset and is rejected after it (context built with
    `CookieValidatePrincipalContext`, issued 2 minutes before now so the interval has passed); a connection registered for the person in
    `ConnectionRegistry` is aborted.
  - `POST /api/auth/invite` is asked before redeeming in `a_person_with_a_name_keeps_it` (a used invite answers 403).
  - Pin both routes as `Audience.Anonymous`.
- [ ] **Step 2:** Run the class. Expected: FAIL.
- [ ] **Step 3:** Implement, following `PasskeyRegister.cs`'s gate/validate/post shape and its idiom-deviation comment where Identity's writes decide the answer.
- [ ] **Step 4:** Run the class, `EndpointAuthorizationTests`, `PasskeyEndpointTests`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(auth): an invite link sets a name and password, and a new one resets it`.

### Task 4: Settings → Sign-in routes

**Files:**
- Create: `src/Meshstead.Web/Auth/MySignIn.cs`
- Modify: the sign-in paths (Tasks 2-3 routes and `PasskeySignIn`, `PasskeyRegister`): put the sign-in time in the cookie's `AuthenticationProperties.Items["meshstead.signed-in-at"]` (ISO 8601 UTC from `TimeProvider`) on every sign-in; one helper `SignIns.PropertiesNow(TimeProvider)` in `MySignIn.cs` used by all four.
- Modify: `EndpointAuthorizationTests.cs`, `tests/Meshstead.Web.Tests/TestAuthHandler.cs` (reads `X-Test-Signed-In-At` into the ticket's properties)
- Test: `tests/Meshstead.Web.Tests/Api/MySignInTests.cs`

**Interfaces:**
- Produces (all `Audience.Member`, the caller is `[NotBody] Person caller`):
  - `GET /api/me/sign-in` → `record MySignInInfo(string? Name, bool Passkey, bool Password, string Suggested)` (`Name` null when not chosen; `Suggested` from the display name when not chosen).
  - `POST /api/me/password`, body `record ChangePassword(string CurrentPassword, string NewPassword)`, rate-limited: no password yet → 400 `WrongCurrentTitle` (there is nothing to match); wrong current → 400 `WrongCurrentTitle` and counts a failed access (`AccessFailedAsync`); a locked login → 400 `WrongCurrentTitle` too; new password checked against the name; `ChangePasswordAsync`, `UpdateSecurityStampAsync`, then `SignInAsync` again (this session stays) → 204.
  - `POST /api/me/sign-in-name`, body `record RenameSignIn(string Name, string Password)`, rate-limited: needs a password (400
    `WrongCurrentTitle` if wrong or none), name rules (400/409) → one `UpdateAsync` with the new name and stamp, sign in again → 204.
  - `POST /api/me/password/new`, body `record AddPassword(string Name, string Password)`, rate-limited: has a password → 409 `AlreadyHasPasswordTitle`; signed in more than 10 minutes ago (the item above; missing counts as long ago) → 403 `NotRecentTitle`; name rules (400/409); password rules; `SetUserNameAsync`, `AddPasswordAsync`, `UpdateSecurityStampAsync`, `SignInAsync` → 204.
- The recency rule reads the sign-in time from `HttpContext.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties`,
  which is the cookie's in production and the test handler's in tests (it reads an `X-Test-Signed-In-At` header into the ticket's
  properties, test-only). The cookie handler copies `Items` on renewal (Codex, from source), so no refresh test is needed.

- [ ] **Step 1: Failing tests** `MySignInTests`:
  - `me_sign_in_says_how_i_sign_in`: passkey-only login (hex name, no hash) → `Name` null, `Password` false, `Suggested` from display name; with a password → name and `Password` true. (`Passkey` = the login has at least one passkey: `users.GetPasskeysAsync`.)
  - `changing_needs_the_current_password`: wrong current → 400 title; right → 204; old password no longer signs in, new one does.
  - `renaming_needs_the_password`: wrong password → 400; right → 204 and the new name signs in, the old does not.
  - `adding_a_password_needs_a_recent_sign_in`: signed in 11 minutes ago (header) → 403 `NotRecentTitle`; 2 minutes ago → 204; then sign-in with it → 204; again → 409.
  - Pin the four routes as `Audience.Member`.
- [ ] **Step 2:** Run the class. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the class and `EndpointAuthorizationTests`. Expected: PASS.
- [ ] **Step 5:** Commit `feat(auth): Settings can change a password or add a name and password`.

### Task 5: What admins see

**Files:**
- Create: `src/Meshstead.Web/Admin/AdminPeopleSignIn.cs`
- Modify: `EndpointAuthorizationTests.cs`
- Test: `tests/Meshstead.Web.Tests/Admin/AdminPeopleSignInTests.cs`

**Interfaces:**
- Produces: `GET /api/admin/people/sign-in`, `[Authorize(Policy = Policies.Admin)]` → `IReadOnlyList<PersonSignIn>`, `record PersonSignIn(Guid PersonId, string? Name, bool Passkey, bool Password)` for every person in the caller's org (a person without a login: `Name` null, both false).

- [ ] **Step 1: Failing tests:**
  - `admins_see_each_persons_name_and_ways`: three people (passkey-only with a real passkey row seeded through `AddOrUpdatePasskeyAsync` with a made-up `UserPasskeyInfo`,
    password, none) → the three shapes; a person of another org absent.
  - `members_are_refused_and_the_people_list_carries_no_sign_in_fields` (Review Focus 5): a member → 403; the member's `GET /api/people` JSON has no property named `name`/`signInName`/`password`/`passkey` on any item (assert the item's property set equals the set before this change, read from the current `PersonSummary`).
  - Pin as `Audience.AdminPolicy`.
- [ ] **Step 2:** Run. Expected: FAIL.
- [ ] **Step 3:** Implement: people from Marten for the org; logins from `UserManager.Users` where `Id` in those ids (one query), passkeys from the Identity db's passkey set (one query, grouped).
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit `feat(admin): how each person signs in`.

### Task 6: The pages

**Files:**
- Modify: `web/src/features/auth/api.ts`, `web/src/features/auth/pages/RegisterPage.vue`, `web/src/features/auth/pages/SignInPage.vue`, `web/src/features/admin/api.ts`, `web/src/features/admin/pages/PeoplePage.vue`, `web/src/features/admin/components/InviteLink.vue` (copy only), `web/src/features/settings/pages/SettingsIndexPage.vue`, `web/src/app/router.ts`
- Modify also: `web/src/features/setup/pages/SetupPage.vue` (after setup, the same chooser with the issued invite, instead of calling
  `registerPasskey` directly), `web/tests/SetupPage.spec.ts`
- Create: `web/src/features/settings/pages/SignInSettingsPage.vue`, `web/src/features/settings/signInApi.ts`,
  `web/src/features/auth/components/SignInChooser.vue` (props `inviteCode`; asks `getInvite` first; emits `done`), used by RegisterPage and SetupPage
- Test: `web/tests/register.spec.ts`, `web/tests/SignInPage.spec.ts` (new), `web/tests/PeoplePage.spec.ts`, `web/tests/SignInSettingsPage.spec.ts` (new)

**Interfaces:**
- Consumes: every route of Tasks 2-5, by the record shapes above (JSON camelCase).
- Produces: `signInWithPassword(name, password)`, `getInvite(code)`, `registerPassword(code, name | null, password)` in `auth/api.ts`; `getMySignIn`, `changePassword`, `addPassword` in `settings/signInApi.ts`; `listSignIns` in `admin/api.ts`. Route `/settings/sign-in`, name `settings-sign-in`.

Copy (exact):
- Register heading stays "You're invited in"; lead: "Choose how you'll sign in." Passkey part: button "Create my passkey" with "Your phone or computer asks for your fingerprint, face or PIN." Password part: "Or a name and password", fields "Sign-in name" (prefilled with `suggested`, shown only when `hasName` is false) and "Password" (`autocomplete="new-password"`, hint "At least 10 characters. A few words together works well."), button "Create my sign-in".
- Sign-in lead: "Sign in with a passkey, or your name and password." Passkey button first; then fields "Sign-in name" (`autocomplete="username"`) and "Password" (`autocomplete="current-password"`), button "Sign in". Below both, the existing "New here?" line. Layout as a list of ways (a later SSO button goes in it).
- Settings index: a "Sign-in" entry. Page: "You sign in with: …"; change form (current, new); or, without a password, name + password with "Add a password".
- People: each row "Signs in with: passkey" / "password" / "passkey and password" / "not yet", and the name in mono when there is one. The button "New invite link" becomes "New sign-in link"; `InviteLink.vue` adds "It also lets them set a new password."

- [ ] **Step 1: Failing tests** (Vitest, mocking the api modules as the existing specs do): register shows both ways, hides the name field when `hasName`, sends `null` name then; sign-in page posts name and password and shows the 401 title from the problem; People shows the four phrasings; Settings page shows change vs add by `password`; Setup, after its form, shows the chooser and a password choice finishes setup.
- [ ] **Step 2:** `remote-web.sh <wt> exec vitest run tests/register.spec.ts tests/SignInPage.spec.ts tests/PeoplePage.spec.ts tests/SignInSettingsPage.spec.ts`. Expected: FAIL.
- [ ] **Step 3:** Implement in the pages' existing style (shadcn-vue `Input`, `Label`, `Button`, `Alert`); problems' titles shown as the error text.
- [ ] **Step 4:** Same command, then `remote-web.sh <wt> test` and `remote-web.sh <wt> typecheck`. Expected: PASS, typecheck clean.
- [ ] **Step 5:** Commit `feat(web): sign in with a name and password; the sign-in settings page; how people sign in`.

### Task 7: Docs, the end-to-end run, the gate

**Files:**
- Modify: `README.md` (sign-in: either way; resets are a new link), `docs/handoff/deployment-reference.md` (the per-address limit needs `Meshstead:Proxy:KnownProxies` to name the proxy, else it is install-wide), `docs/handoff/roadmap.md` (5a.3's "Next" → built), `web/e2e/meshstead.spec.ts`

- [ ] **Step 0:** Before the PR: in the APPSVR2 `.env`, confirm (without printing values) that `Meshstead__Proxy__KnownProxies` names the
  Traefik and/or Caddy address; record it in the PR so the deploy knows forwarded headers keep working.
- [ ] **Step 1:** e2e: add one flow: a new person's link → name and password → signed in → sign out → sign in with them. Run per the e2e's own instructions on APPSVR2; if it cannot run there, say so and why.
- [ ] **Step 2:** Docs as listed.
- [ ] **Step 3:** Full suites on APPSVR2: Core, Web, Sandbox (no change expected), Vue (`remote-web.sh test` + `typecheck`). Record totals in the PR.
- [ ] **Step 4:** Commit `docs: password sign-in`; open the PR to `dev`.
