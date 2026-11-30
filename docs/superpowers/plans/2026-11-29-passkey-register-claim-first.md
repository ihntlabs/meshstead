# Sign-in follow-ups to PR #240: passkey registration claims the invite; a chat opened with an old cookie is refused

**Goal:** an invite link redeems once, whichever ways race on it; a password reset leaves no chat open on an old cookie.

## 1. Passkey registration claims the invite first

**Found:** PR #240's Task 3 review, M1. `PasskeyRegisterEndpoint.Post` (src/Meshstead.Web/Auth/PasskeyRegister.cs:57-83) creates the
login and stores the passkey, then marks the invite used with `session.Store`, which Wolverine commits after the method returns. Since
#240 `Invite` has optimistic concurrency, so when another registration (passkey or password) used the invite between this request's
gate and its commit, the commit fails (the host maps it to 409, Program.cs:550) with the passkey already stored. One link gave two
credentials. Rare (two holders of one link at once), but a credential path.

### Change

`PasskeyRegisterEndpoint.Post`, in the shape of `PasswordRegisterEndpoint.Post`:
1. `Invites.ClaimAsync(store, invite.Invite, now, ct)` first; false → `Results.Problem(Invites.InvalidInvite())` (403), nothing written.
2. No login → `CreateAsync`; then `AddOrUpdatePasskeyAsync`. A failed result from either → `Invites.UnclaimAsync`, then the titled
   500 as now; a throw → unclaim, rethrow. (Round 2 ruling: Codex noted the EF store may keep the credential when `UserManager`'s update
   then fails. The ceremony verified it for the invited person, so it is that person's own passkey, and giving the link back lets them
   retry, which is the link's purpose; keeping the link spent would strand a first admin on an ordinary failure.)
4. `person.HasLogin = true; session.Store(person); await session.SaveChangesAsync(ct);`, then sign in as now; 204.
New parameters `IDocumentStore store`, `CancellationToken ct`; the idiom comment says why the claim commits first.

### The claim (Invites.cs, both routes)

`ClaimAsync` becomes one conditional UPDATE that never inserts (Codex round 2: Marten 9.59's versioned `Store` and `UpdateExpectedVersion`
both upsert, so a claim on an invite the admin withdrew re-inserts it): it sets `UsedAt` only where the row exists, `UsedAt` is null and
`ExpiresAt` is after the claim's own now (an invite that expired since the gate loses too), and reports whether one row changed. SQL on
the invite table through the session's connection, or Marten's patch API if it can report the row; the implementer picks and says why.

### Accepted (rulings)

- Round 2: an admin issuing a new link in the same milliseconds as a failing registration can leave the old link usable beside the
  new one (reissue skips the claimed row, then the claim is given back). Both are the same person's links; closing it needs a lock
  shared by reissue and unclaim. Not fixed.
- A process that dies between the claim and Identity's write leaves the link used with no credential: the person needs a new link. For the
first admin there is no other admin to issue one. Rare (a crash inside one request); the password route has had the same since #240.
Recorded for the owner, not fixed here.

## 2. A chat opened with an old cookie after a reset is refused

**Found:** Codex, reviewing #240's code. The stamp is checked once a minute (IdentitySetup.cs:34), and a reset closes open chats
(`SignIns.CloseChatsOnceSent`). A chat connection opened inside that minute with the old cookie is not closed, and it lives on past
the minute, because the hub keeps the principal it connected with (ChatHub.cs:14).

### Change

`ChatHub.OnConnectedAsync` checks the connection's principal with `SignInManager.ValidateSecurityStampAsync(Context.User)` (Identity's
own check, against the stored stamp) **after** it registers the connection; a stale stamp → unregister and `Context.Abort()`. Registering
first closes the race Codex found (validation reads the old stamp, the reset commits and closes the registry's connections, then the
hub registers): a connection registered before the reset's close is closed by it, and one registered after sees the new stamp. Only a
principal from the Identity application cookie is checked (the tests' header scheme carries no stamp). One DB read per chat connection.

Also (Codex round 2): `PasswordRegisterEndpoint.Post` registers `SignIns.CloseChatsOnceSent` as soon as Identity's write succeeds, not
after the person's save and the sign-in, so a throw after the new password is in place still closes old chats.

## Tests

- `a_registration_on_an_invite_used_meanwhile_is_the_403_and_stores_nothing` (AuthCallerTests, `Post` called directly, the passkey
  passed in, an `HttpContext` on the accessor so the old path reaches its 204): a real person and invite; the invite read twice; one copy
  claimed; `Post` with the stale copy → 403, no login. RED today (204 and a stored passkey).
- `a_claim_on_a_withdrawn_or_expired_invite_loses` (PasswordRegisterTests, next to `one_invite_redeems_once`): Invites called directly;
  RED today for the withdrawn one (re-inserted).
- `a_chat_opened_with_a_cookie_from_before_the_reset_is_closed` (in the hub's tests): a real application cookie issued less than a minute before a reset;
  after the reset, a hub connection with it is closed (assert the closure or a failed invocation: SignalR completes the handshake before
  `OnConnectedAsync`). RED today.

The full Web suite on APPSVR2, plus the e2e flow (it registers by passkey through the invite page).
