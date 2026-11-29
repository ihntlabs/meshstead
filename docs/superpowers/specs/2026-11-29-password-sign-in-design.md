# Sign-in with a name and password

Status: draft for the owner, 2026-11-29. Roadmap 5a.3's "Next" (owner, 2026-11-28).

## Why

Some of the people who will use Meshstead have no device that does passkeys well. A name and password is a first-class way in,
not a fallback, and an admin can reset it (owner, 2026-11-28). For everyone, admins included (owner, 2026-11-29). Later, corporate
self-installs will want single sign-on (owner, 2026-11-29): nothing here may stand in its way.

## How it works today

- An admin adds a person (Admin → People, `POST /api/people`); first-run setup does the same for the first admin (`POST /api/setup`).
  Each gets an invite: a 72-hour, one-time code (`Invite`, Marten).
- The invite page (`RegisterPage.vue`) registers a passkey (`/api/auth/passkey/register[/options]`). That creates the login
  (`MeshsteadUser`, ASP.NET Identity on EF Core, `Id = PersonId`, `UserName` = the person id in hex), marks the invite used and
  `Person.HasLogin`, and signs in (cookie `meshstead.auth`, 30 days, sliding).
- The sign-in page offers only "Sign in with a passkey". A lost passkey: an admin issues a new link (`POST /api/people/{id}/invite`,
  which withdraws unused ones); the person registers another passkey on the same login.
- Identity's tables already have `UserName`/`NormalizedUserName` (unique index), `PasswordHash`, `SecurityStamp`, the lockout columns and
  `AspNetUserLogins` (external logins: provider + key). No rate limiting exists anywhere in the web app.

## Goals

1. The invite page offers two ways, equally: a passkey, or a sign-in name and password. Either one uses the invite. Setup's first-admin
   link is the same page, so the owner can choose a password too.
2. The sign-in page takes a name and password as well as a passkey.
3. An admin reset is the link they already issue: a person who opens a new link may set a new password (and/or add a passkey). Setting
   a password through a link replaces the old one and signs that person out everywhere else.
4. A signed-in person can, in Settings: change their password (with the current one), or add a name and password if they have only
   a passkey.
5. Admin → People shows, per person, how they sign in (passkey, password, both) and their sign-in name.
6. Guessing is slow: a per-account lockout and a per-address limit on the password route.

## Non-goals

- Single sign-on itself (OIDC/SAML). Later; see "Leaving room for SSO".
- A second factor for passwords. Email or SMS anything (Meshstead sends no mail): resets go through an admin's link only.
- Managing passkeys from Settings (list, remove, add while signed in). Adding one goes through a new link, as now.
- Password complexity rules or forced expiry (both make passwords worse, NIST SP 800-63B).
- An install-wide switch to turn passwords off. Not now; it arrives with SSO.

## Anti-goals (a failure even if it works)

- Telling an anonymous caller whether a name exists: a wrong name and a wrong password get the same answer, in about the same time.
  (Choosing a name must say "taken"; that is open only to someone holding a valid invite or signed in, and is rate-limited: accepted,
  my call.)
- A password, or a hash, in any log, problem detail, event or agent context.
- A reset that leaves the old password or old sessions working.
- An admin learning or choosing someone's password. Admins issue links; only the person sets the password.
- Sign-in names leaking into how people are addressed. Rooms, mentions and agents keep using `DisplayName`; the sign-in name is only
  for signing in.

## Approaches

1. **ASP.NET Identity's own password support on the existing login (chosen).** The login, hasher (PBKDF2, versioned), timing-safe
   verify, lockout and security stamp are already there; the work is routes, pages and a limiter.
2. A separate sign-in server (Authelia, Keycloak): another service to install and run; works against the simple install.
3. Emailed sign-in links: Meshstead sends no mail, and the people this is for may not have mail on that device.
4. Our own password code: easy to get subtly wrong where Identity already gets it right.

## Decisions

### The sign-in name

- The person chooses it, on the invite page or in Settings, the first time they set a password; the page suggests one from their display
  name (lower case, spaces to dots, other characters dropped). It is stored in `UserName`; Identity's `NormalizedUserName` makes it
  unique without regard to case.
- 3 to 32 characters: letters a-z, digits, `.`, `_`, `-`; starts with a letter or digit. Taken: "That name is taken; try another."
- A passkey-only login keeps its hex `UserName`; Admin → People shows no name for it. A name, once chosen, is changed only by the person
  in Settings (re-entering their password). (My call: an admin rename would be a second way to take over a sign-in.)

### The password

- 10 to 128 characters, any characters, spaces allowed; no other rules (Identity's digit/upper/symbol requirements off).
- Refused if it is the sign-in name, or on a list of the 10,000 most common passwords (shipped in the repo, compared in lower case).
- Hashed by Identity's `PasswordHasher` (its current default; it rehashes on sign-in when the default changes).

### Signing in

- `POST /api/auth/password/signin` with `{ name, password }`, anonymous. Success: the same cookie as a passkey, persistent. Failure: one
  401 title for every case ("That name and password don't match."), and a locked account gets the same 401 (it does not say it is
  locked, my call, so a guesser learns nothing). Identity's `CheckPasswordSignInAsync` with `lockoutOnFailure: true`; an unknown name
  still runs a hash so the time is alike.
- Lockout: 5 wrong passwords in a row lock the account for 15 minutes (Identity's counters; its default is 5 minutes, so
  `LockoutOptions.DefaultLockoutTimeSpan` is set explicitly). A correct password resets the count.
  A passkey sign-in still works while the password is locked (so a guesser cannot lock out someone who has a passkey).
  Identity's own passkey sign-in refuses a locked-out user (its pre-sign-in check), so the passkey route must not go through that
  check for lockout; the builder confirms how, and a test pins it.
- Per address: at most 10 password attempts per minute per client address (ASP.NET Core rate limiter, keyed on the address after the
  forwarded-headers middleware); over it, 429 "Too many tries; wait a minute." The limit covers every route that takes a password or
  chooses a name: sign-in, invite registration, change, and set in Settings. The address is the real client only when the proxy in front
  (Caddy from `--domain`, or this host's Traefik) is in `Meshstead:Proxy:KnownProxies`; otherwise every request looks like the proxy and
  the limit is install-wide. The per-account lockout is the main guard; the per-address limit is the second. The deployment reference
  says so (my call: no startup check).

### Through an invite link

- `POST /api/auth/password/register` with `{ inviteCode, name, password }`, anonymous, gated exactly like the passkey route
  (`Invites.GateAsync`: missing, used, expired, orphaned → the same 403). Creates the login if there is none (as the passkey route does),
  sets the name if the login has none (the name field is shown only then), sets the password (replacing any), updates the security
  stamp, clears any lockout, marks the invite used and `HasLogin`, and signs in.
- The page shows both ways from the start; neither is hidden behind the other. Copy: "Choose how you'll sign in" then the passkey
  button with its one-line explanation, and a name and password form.

### Settings → Sign-in (new page)

- Shows the sign-in name if any and which ways this person has.
- Change password: current password, new password. Updates the stamp and keeps this session (re-signs it in).
- No password yet: choose a name and password; requires a recent sign-in (within 10 minutes, my call) since there is no current password
  to prove.

### Admin → People

- `GET /api/people` serves every member (the chat uses it), so the sign-in name and ways never go in it. A new admin-only route,
  `GET /api/admin/people/sign-in`, answers per person `{ personId, name?, passkey, password }`; the People page reads both (my call).
- Each person: "Signs in with: passkey / password / passkey and password / not yet", and the sign-in name.
- The existing "new link" button keeps its behavior; its text and its dialog say it also resets a password. No admin sees or sets one.

### Sessions

- Setting a password through a link, and changing it in Settings, update the security stamp. Other sessions end at their next check:
  the cookie's stamp validation interval is set to 1 minute (from Identity's default 30). The builder must confirm the stamp validator is
  actually registered with `AddIdentityCore` + `AddSignInManager` + `AddIdentityCookies`; if not, register it.

## Leaving room for SSO

- The person (`Person`, Marten) and the login (`MeshsteadUser`, Identity) stay separate, joined by id. SSO will add rows to
  `AspNetUserLogins` on the same login; nothing here uses the sign-in name as an identity anywhere else.
- The sign-in page's layout has a place for further ways below the two (the SSO button later); nothing assumes there are exactly two.
- The password routes check one predicate, "passwords allowed for this install", that is always true now: SSO's switch will be that.

## Constraints

- Plan first, Codex reviews the plan, then build; tests proportionate (credentials: the refusal paths, the lockout, the reset ending old
  sessions, and the same answer for a wrong name and a wrong password are worth a test each).
- Wolverine HTTP endpoints in the existing style (`LoadAsync`/`ValidateAsync` gates, titled problem details).
- No new service, no change to the install.

## Left to the builder

The common-password list's source (a well-known public list, its licence noted), the exact Vue layout within the existing auth pages'
style, and the EF migration if any column needs it (none expected).
