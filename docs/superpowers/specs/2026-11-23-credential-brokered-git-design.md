# Meshstead: credential-brokered Git (design)

Status: written for owner review, 2026-11-23. The owner approved the approach and all five design sections in
conversation on 2026-11-22/23. This document records that design without expanding it into generic credentialed runs.

## Why

An agent's workspace can already use anonymous HTTPS through the egress proxy. It cannot work with a private Git
repository or push as a person without somebody putting a credential where the agent, the model, a file, or a process
can read it. Copying a host repository into the machine would be a different compromise: a host path would become
workspace state.

The useful result is ordinary Git work without either compromise:

- a person connects GitHub once;
- an agent runs ordinary `git clone`, `fetch`, `pull`, and `push` commands;
- the real credential stays in the core and goes only to GitHub over verified TLS;
- the workspace never holds a real token, a placeholder token, a proxy CA key, or a host-mounted repository;
- credential use is attributable and visible without claiming that an attempted push succeeded.

## Owner rulings and scope

1. **GitHub is first.** Other providers come later through the same narrow seam; arbitrary HTTPS Git hosting is not in
   this slice.
2. **Ordinary Git commands are required.** Dedicated clone/fetch/push tools would not meet the workflow goal. Local
   edit/add/commit work remains ordinary workspace Git.
3. **The connection's GitHub permissions are the whole repository scope.** Meshstead adds no repository ACL and no
   per-push card. The person is responsible for choosing the token's repositories and permissions. Existing
   force-push approval remains unchanged. (Amended by the owner 2026-11-24: a push whose command shows it deletes on the
   remote - `--delete`, `--mirror`, `--prune`, `:branch` - asks too, under its own rule, since with a credential it is real.)
4. **Credential-brokered Git is a core capability; GitHub is its first Git provider plugin.** The core owns the
   protocol, leases, authorization boundary, revocation, and audit. The plugin describes and checks a provider. No
   dynamic loader, out-of-process plugin host, or generalized provider SDK is added.
5. **Use the narrow HTTP-upgrade design, not generic TLS interception.** A local probe with real Git confirmed that an
   environment-supplied `insteadOf` rule produces an absolute-form HTTP smart-Git request while leaving the saved
   remote URL unchanged.
6. **No private-workspace-only fork of the capability.** The authenticated speaker owns the connection in a private
   chat, a shared room, or their own job. No new grant/delegation system is built. A turn with no accountable person
   gets no lease of its own. A lease belongs to the command window, not an individual process: any process or Git hook
   already able to run in that workspace during the window can make requests under it. In a shared room this includes
   other members' processes; the person must choose the token's repository scope with that in mind.
7. **The existing authenticated-settings bar governs connection management**, as it does model-key management today.
   The unbuilt general passkey step-up system remains C2a work and is not silently recreated here.
8. **Microsandbox and the deferred microVM work stay deferred.** Both existing machine backends use the same broker.

## What exists at the base (`origin/dev` `dea60d3`)

- A machine has no network interface. Its forwarder reaches one workspace socket (or the microVM's vsock equivalent),
  and the sandbox service sends the core an `EgressPreamble` containing the socket's workspace key, `EgressKind`, host,
  and port.
- `EgressListener`, `EgressWindows`, and `EgressDecision` admit connections only during a command window. The core dials
  through `GuardedConnector`; `EgressRelay` then copies bytes without reading the TLS stream.
- The plain-HTTP form is parsed only far enough to frame it and is refused by policy. Only `CONNECT` to 443 is open for
  ordinary public egress.
- `CommandRun` opens and closes each command's network window and writes the resulting `NetworkUse` row with the
  command result's visibility.
- `Connection`, `SecretBlob`, `ConnectionStore`, `SecretBox`, and `ConnectionSecrets` already provide one encrypted,
  owner-scoped connection per org, owner, and kind. `ConnectionStore` is their only reader/writer.
- `IConnectionKind` and `IMeshsteadPlugin` already register catalog or address-based connection kinds. Home Assistant
  is an in-process, shipped plugin. There is no production Settings connection page or connection-entry endpoint yet.
- `RunRequest` has no environment field. Container exec and microVM guest exec already have internal environment
  paths; `ExecRequest` deliberately rejects loader/shell steering variable names.
- `NetworkUse` already supplies insert-only, visibility-protected, 30-day network history, deleted with its chat or
  room. It currently records host, port, verdict, counts, bytes, and cuts, never URL paths or content.

The missing pieces are a Git provider descriptor, a usable connection surface, a non-secret way to tell a run which
Git transports to enable, a content-aware Git broker, connection revocation, and credential-use audit entries.

## Goals

1. A private GitHub repository can be cloned, fetched, pulled, and pushed with ordinary Git commands.
2. The model and workspace never receive the real credential, and the core never puts it in `RunRequest`, argv, a
   guest environment, a workspace file, a log, a span, an event, or an audit record.
3. The broker signs only recognized Git smart-HTTP requests for the connected provider, with verified upstream TLS.
4. Connection removal or replacement cuts existing use and closes the stale-lease registration race.
5. The existing network history shows which account, repository, and operation used the broker under each command
   window, under the command's existing visibility and retention. It attributes the command window, not a nested process
   or Git hook.
6. Both container and microVM backends pass the same real-Git contract.
7. A readable store with no connection means no behavior change for today's anonymous HTTPS Git path. A store outage
   cannot prove that no connection exists: it yields unavailable provider descriptors instead, so even public GitHub
   transport through that provider fails closed until the store can be read. Other providers and ordinary egress are
   unaffected.

## Non-goals and explicit exclusions

- SSH Git, arbitrary provider APIs, Git LFS, dumb HTTP/WebDAV Git, generic credentialed scripts, generic C6 placeholder
  environment variables, real-value mode, one-shot credentialed containers, and read-only credentialed workspaces.
- A per-install interception CA or trust injection into machine images.
- A repository allowlist, a new per-push approval mode, member grants, dynamic plugin loading, or a general secrets
  manager.
- A host repository mount, host-side worktree, bundle exchange protocol, or Git process running against the workspace
  on the host.
- GitHub App installation tokens in this first slice. The connection is a fine-grained PAT; the broker seam does not
  preclude a later token type.

These exclusions are deliberate scope cuts, not claims that the generic C6 design is wrong. This feature attaches no
credential or placeholder to the guest at all, so C6's guest-environment, one-shot-container, and real-value machinery
is not the mechanism being used.

## Rejected approaches

### Generic TLS-intercepting placeholder proxy

This would preserve the original HTTPS transport inside the machine, but requires a per-install CA, protected key
storage, trust configuration for several runtimes, placeholder handling, and pinned-client caveats. It still needs the
same Git request parsing and streaming. None of that is needed when only Git smart HTTP is in scope.

### Core-side Git and bundle exchange

This would avoid an HTTP broker but make the core synchronize untrusted repositories and refs with workspace state.
It adds Git and filesystem machinery to the most sensitive process and makes ordinary transparent commands harder.

### Dedicated remote-operation tools

Fixed-argument tools simplify some parsing but fail the owner's ordinary-Git-command requirement. They would also
leave ordinary commands as a second, differently behaving path.

## Architecture

### The boundary

The core capability is provider-neutral. GitHub-specific setup lives in a shipped plugin; no GitHub literal belongs in
the sandbox's environment construction or the generic HTTP framing code.

A narrow descriptor extends the existing connection-kind seam:

```text
IGitConnectionKind : IConnectionKind
    GitHost                 canonical catalog host, such as github.com
    HttpsRemotePrefix       https://github.com/
    GitAuthentication       BasicAccountPassword
```

`BasicAccountPassword` means that the core constructs HTTP Basic from the stored account login and secret. It does not
give plugin code the stored secret. A provider's `CheckAsync` still uses its ordinary `IConnectionKind.Auth`; GitHub's
PAT check uses Bearer against its API, while the Git broker uses the descriptor's Basic rule.

The existing `AddMeshsteadPlugin` path registers connection kinds. Kinds implementing `IGitConnectionKind` are also
available to the core's Git broker catalog. There is no second plugin property or loader.

The GitHub plugin supplies:

- kind id `github`, display name, token-entry help, and GitHub's help link;
- catalog hosts `api.github.com` (candidate validation) and `github.com` (Git);
- PAT validation through `GET https://api.github.com/user`, using the existing guarded connection transport and Bearer
  authentication, with `User-Agent: Meshstead` and `Accept: application/vnd.github+json`;
- the returned login as the connection's account, accepted unchanged only when it matches GitHub's 1–39 ASCII
  letter/digit/hyphen shape; hidden, formatted, over-long, or otherwise malformed logins are a fixed validation problem,
  never flattened into a different Basic username;
- the Git descriptor above.

Provider response bodies, exception messages, and headers are never copied into a stored problem, log, or model-facing
error. Before a transport is made, the core checks that the descriptor's remote prefix is exactly
`https://{GitHost}/` and that its host is canonical.

### Run resolution and leases

`CommandRun` uses a scoped `IGitBrokerAccess` to resolve Git connections for the authenticated speaker. The resolver:

- accepts exactly one initiator that is `Person(ctx.Speaker)`, or exactly one Job initiator in the owner's private
  room with the owner as the whole audience (`TurnContextBuilder` binds that job's `ActsFor` to `ctx.Speaker`);
  multiple initiators, an agent root, a job-shaped context outside that owner-private shape, and another person's job
  get no lease;
- uses only `ctx.Speaker` and registered provider kinds, never a person, connection id, account, host, or owner from
  model arguments or content;
- works for private and shared-room commands without changing result visibility;
- returns no lease to an agent-rooted chain with no accountable person;
- distinguishes no connection (ordinary anonymous Git remains available) from a connection that exists but cannot be
  read (that provider's broker fails closed).

A lease holds only in core memory: provider descriptor, connection id, account login, and secret. A connection record
that cannot be decrypted yields an unavailable broker descriptor, not a real lease and not a failure of unrelated
network access.

The command window is registered **before** asynchronous connection resolution. The window then carries the resolved
leases and the non-secret transport descriptors used in `RunRequest`. This ordering is part of revocation correctness:
a cut landing while the store is read is applied when the lease arrives.

Concurrent commands of one workspace need one explicit rule because an egress connection attaches to every window open
when it arrives. A broker connection is admitted only when **every** open window carries the same provider and
connection id. A still-resolving, missing, unavailable, revoked, or different lease in any one refuses the connection;
there is no "newest window wins" credential selection. This Git-pending ambiguity applies once the window's org policy
has arrived; a window still reading that policy keeps today's ordinary `Off` precedence. If every window has resolved
with no descriptor for that provider, the request instead keeps today's ordinary `HttpNotOpen` behavior. Existing
attempt-rate and open-count limits are checked again after a successful Git intersection, so a brokered request can
still be `TooFast` or `TooMany`. The credential use is recorded on every
open window, as its network bytes already are. Same-person concurrent commands using the same connection work;
overlapping commands that would make the credential ambiguous get a fixed retryable refusal.

### Sandbox protocol 6

`RunRequest` gains an optional, additive list of non-secret Git transport descriptors. Each descriptor identifies the
provider kind and canonical host; the source and transport prefixes are derived, not arbitrary caller-supplied URLs.
The list holds at most eight entries, has no duplicate provider or remote prefix, and contains no credential. Catalog
and sandbox use one shared DNS-only Git-host grammar (no underscore or IP-literal providers in this slice), so a
provider cannot validate in core and then be refused by the sandbox. Null/missing kind or host members get the same
fixed 400 as other invalid descriptor shapes.

Protocol 6 is a lockstep core+sandbox change. An older sandbox ignores an additive JSON field, so mixed deployment is
not used: without the environment, an ordinary private clone would become an anonymous HTTPS attempt rather than a
brokered one. As a fail-closed backstop, the core's run client checks `/status` before a run carrying Git transports and
refuses a sandbox below 6 without sending the run; a run with no Git transports keeps today's request path.

The sandbox validates the descriptor shape and converts it to a fixed environment on the exec path. For one provider:

```text
GIT_CONFIG_COUNT=1
GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf
GIT_CONFIG_VALUE_0=https://github.com/
GIT_TERMINAL_PROMPT=0
```

For multiple future providers the numbered key/value pairs continue under one count. No arbitrary environment API is
added to `RunRequest`; `RunSpec` and the backend exec paths carry the fixed result. Existing guest rules forbidding
`LD_*`, `GCONV_PATH`, `LOCPATH`, `BASH_ENV`, and `ENV` remain unchanged.

This changes no machine-profile environment, container create flags, runtime image, or seal golden.

### Request flow

1. The agent runs an ordinary Git command.
2. A run gets non-secret transport descriptors for each of its usable or explicitly unavailable Git connections, and
   no other descriptor. With no connection, no descriptor is sent and today's anonymous HTTPS behavior is unchanged.
3. Git's process-local `insteadOf` rule rewrites `https://github.com/...` to `http://github.com:443/...` for transport.
   The saved remote remains HTTPS.
4. Git uses the existing HTTP proxy. The sandbox's existing parser reads one bounded request head and frames
   `HTTP github.com 443` under the socket's workspace key.
5. `EgressDecision` permits this otherwise-closed HTTP kind only for a registered Git transport shared by every active
   command window on the connection, under the lease-intersection rule above. All other plain HTTP stays refused.
6. `EgressListener` hands that admitted connection to `GitHttpBroker`, not `EgressRelay`. The ordinary CONNECT path is
   byte-for-byte unchanged. For the broker path, the listener's transport-level `OK` releases the request head that the
   sandbox is holding; it does not mean the request has passed the smart-Git allowlist or reached upstream.
7. The broker validates the smart-Git request before opening upstream or attaching authorization, creates the provider
   authorization in core memory, and sends it through a fresh guarded, verified HTTPS connection.
8. The response streams back through the existing socket/vsock path. The window's close or a revocation cuts the
   exchange and drops the lease.

There is no new listener, background service, container, CA, or host mount.

## Connection UX and authority

### Settings

Add **Settings → Connections**, populated from registered **Git connection kinds** for this slice. Other kinds'
  existing behavior is not changed.

The provider card shows its server-rendered name, secret label, setup help, and help link. GitHub's copy recommends a
fine-grained PAT limited to the repositories and permissions the agent needs:

- Contents **Read** for clone/fetch/pull;
- Contents **Read and write** when push is wanted.

The person may intentionally choose broader GitHub permissions; Meshstead does not second-guess them with a second
repository ACL. The card also states the window boundary plainly: any process or Git hook in the workspace during a
command can use the connection for any repository the token reaches, including another member's process in a shared
room. Git LFS is refused while the GitHub connection is active rather than silently falling back to anonymous access.

The token field is write-only, cleared after a successful save, and never populated from an existing connection. The
page shows kind, account login, connected time, and Remove. No token, token suffix, or secret fingerprint is returned.

### Endpoints

Three authenticated endpoints, one per file, operate only on registered Git connection kinds and the caller's own
records:

- `GET /api/me/git/connections` — the caller's provider cards/status, no secret;
- `PUT /api/me/git/connections/{kind}` — validate and connect/replace;
- `DELETE /api/me/git/connections/{id}` — remove the caller's connection by its opaque id.

The caller comes from `CallerMiddleware`, never a route or body person. Connect validates through the provider before
`ConnectionStore.SaveAsync`; replacement uses the store's existing unique index and one-commit replacement. If the
install has no usable secrets key, PUT answers one fixed 503 before provider validation, sends no PAT, and writes
nothing. Connect and removal return no provider body or token.

No admin read of another person's connections, general secret reveal, agent-initiated `ask_for_secret`, or broad
credential-card system is added. The prompt tells agents that private provider repositories require the person to
connect the provider in Settings.

## Git smart-HTTP allowlist

The broker implements the documented stateless smart-HTTP services, including `Git-Protocol: version=2`.

| Operation | Accepted request |
|---|---|
| Fetch discovery | `GET /{owner}/{repository}/info/refs?service=git-upload-pack` |
| Fetch/clone/pull | `POST /{owner}/{repository}/git-upload-pack` |
| Push discovery | `GET /{owner}/{repository}/info/refs?service=git-receive-pack` |
| Push | `POST /{owner}/{repository}/git-receive-pack` |

Rules:

- The owner and repository are two non-empty path segments of ordinary GitHub name characters. `.git` is optional.
- Discovery has exactly one query parameter, `service`, with the exact expected value. Service POSTs have no query.
- The request is HTTP/1.1 and its target is absolute-form HTTP for the provider's canonical host at 443, with no
  userinfo or fragment. It is parsed once into the canonical URI used both for these checks and for the upstream
  request; validation and forwarding cannot disagree about the target.
- Encoded separators, dot-segment tricks, non-canonical ports/hosts, additional path suffixes, and every other method
  or service are refused.
- A service POST's content type is exactly the corresponding `application/x-git-*-request` media type.
- Discovery has no body. POST bodies follow the framing rules below.
- No Authorization, Proxy-Authorization, Cookie, Host, Upgrade, or connection-steering value from the workspace is
  forwarded.

The request-header allowlist is limited to Git protocol and representation headers needed by this exchange:
`Accept`, `Accept-Encoding`, `Content-Type`, `Content-Encoding` (exactly `gzip` or `identity`), `Content-Length` or
`Transfer-Encoding`, `Git-Protocol`, `User-Agent`, `Cache-Control`, `Pragma`, `If-Modified-Since`, and `If-None-Match`.
Everything else is dropped. `Content-Encoding` is required for real Git's gzipped upload-pack negotiation; its bytes
and length pass unchanged. `Expect` is consumed locally and never forwarded. `Host` is generated from the provider
descriptor. A workspace `Accept-Encoding` passes unchanged and the response is never transparently decoded.

This is a credential-attachment boundary, not a repository ACL. GitHub still decides whether the token may read or
write the named repository.

## Upstream HTTP, authorization, and redirects

- The broker uses a fresh `GuardedConnectionTransport` handler for one request, with no proxy, no cookie container, no
  automatic redirects, no connection reuse, no automatic response decompression, and normal system
  certificate/hostname validation. An encoded response passes as encoded bytes with its matching representation
  headers; it is never silently transformed while retaining the old length.
- `GuardedConnector` remains below it, including the public-address and host floors. The provider host is fixed by its
  plugin descriptor; no request chooses the dial target.
- HTTP/1.1 exact is required upstream. HTTP/2, HTTP/3, CONNECT, and Upgrade are not broker paths.
- For `BasicAccountPassword`, the core constructs `Basic base64(login:token)` and attaches it to the outbound request.
  The final cut/connection-id check and attachment run under the same window lock as revocation, so a cut cannot land
  between them. The lock selects any still-open window's live lease with that id, not a particular lease object: one
  same-id command may end while another continues. No live lease means `GitUnavailable` and no upstream send, never an
  unsigned fallback. The broker drops the request/lease references in `finally`. The plugin and workspace never see
  this header.
- The upstream request is not retried automatically, whether it is a fetch or a push. Git and the person choose any
  retry.
- A 3xx is returned without the broker following it. For a relative or absolute same-provider `Location`, the response
  writer resolves it against the canonical upstream URI and rewrites the `https://{host}/` prefix to the workspace's
  `http://{host}:443/` transport prefix, so Git's follow-up reaches the broker and is checked and signed afresh. Any
  off-provider `Location` is returned unchanged and never inherits the credential.
- GitHub's 401/403 with a lease is passed through unchanged. It can mean an expired token, insufficient permissions,
  or a missing repository; Meshstead does not turn those into an unsupported diagnosis.

## Streaming and framing

One workspace connection carries exactly one HTTP request. This is simpler and safer than trying to prove that a
pipelined second request received the same checks.

- The existing 16 KiB/10-second request-head bound applies before the core sees the head.
- The core's parser has the same head bound and an idle deadline; it rejects malformed lines and unsupported framing
  before attaching a credential.
- Exactly one of a valid Content-Length or a final, sole chunked Transfer-Encoding may describe a body. Ambiguous or
  conflicting framing is refused.
- Request bodies stream. A Content-Length body uses a bounded stream; a chunked body is decoded and re-chunked by the
  upstream HTTP stack. Bytes after the declared body are never treated as another upstream request.
- For `Expect: 100-continue`, the broker sends one local `100 Continue` only after the request has passed validation,
  then streams the body. The upstream request has `ExpectContinue = false` and no `Expect` header. A later upstream
  failure still ends the exchange honestly.
- `HttpClient.SendAsync` uses `ResponseHeadersRead`; the client's timeout is infinite so its 100-second default cannot
  cut a large upload. The command window and linked cut/idle tokens bound the exchange. A packfile is never buffered
  wholesale in the core.
- Response status and end-to-end representation headers are preserved. Hop-by-hop headers are removed. Every final
  response carries `Connection: close`. A declared-length response keeps that exact length; a chunked response is
  decoded and re-chunked, with the terminating zero chunk written only after a clean upstream end. A response with a
  body but neither declared length nor chunked framing is refused as a bad gateway, because its close cannot prove
  completeness. Bodyless statuses carry no body or chunk terminator. Close-delimited
  output is not an option: the sandbox relay turns a core reset into a clean workspace close, so an unframed truncation
  would look complete.
- A declared-length response is read exactly. A short read, missing final chunk, decompression/framing failure,
  cancellation, or cut aborts before a complete length or terminating zero chunk is sent. After a final response the
  broker shuts down its send side, drains a bounded amount of unread workspace bytes, and closes. The drain is a
  best-effort 16 KiB/1-second guard on the core↔sandbox hop, not a guarantee for an arbitrarily large unread body;
  complete response framing remains the success signal, and a second request can never be signed.
- Existing per-workspace attempt/open limits, idle deadline, byte accounting, command budget, and process cancellation
  apply. There is no second retry or background lifetime after the command window closes.

GitHub submodules use the same provider rule. Other hosts stay on existing egress. Git LFS is not silently treated as
supported because its API and object transfers are outside this allowlist.

## Revocation and lifecycle

Remove and replace publish an ids-only `GitConnectionRevoked` message on the existing durable egress queue after the
connection-store commit. Replacement revokes the old connection id; the new id is unaffected.

`EgressWindows.CutConnection(id)`:

1. records the id as revoked in memory;
2. clears it from every current or still-resolving window;
3. cuts active and dialling broker connections;
4. refuses a stale lease that arrives after the cut.

The in-memory tombstone closes the resolve-before/commit/register-after race. Tombstones last until process restart;
old windows do not survive a restart, and a redelivered command resolves against the store afresh. No secret is in the
message or tombstone.

Closing a command window drops its lease and cuts its broker sessions. The org network switch continues to cut every
workspace connection, brokered or opaque. Machine sleep, undo, and workspace deletion inherit the existing command and
window behavior; no microVM-specific credential lifecycle is added.

An audit-write failure does not change the command result, matching `NetworkUseStore` today. A lease/secret-read
failure disables only that provider's broker and never downgrades another connection's policy.

## Errors and fixed text

- **No connection (with a readable store):** no rewrite; today's anonymous HTTPS Git and normal authentication failure
  remain. A store outage is not treated as no connection.
- **Configured provider unreadable or revoked:** a new `GitUnavailable` wire refusal directs the person to reconnect in
  Settings → Connections. It contains no account, address, token, or provider response.
- **Concurrent commands with different or missing leases:** a new `GitAmbiguous` wire refusal says that another command
  makes the credential ambiguous and to try again when it ends. It never picks a window by recency.
- **Malformed/disallowed broker request:** fixed 400/403 before credential attachment; no request text is echoed. Its
  network verdict is `GitRefused`, with fixed text saying the request is not an allowlisted Git smart-HTTP operation,
  never the misleading `HttpNotOpen` advice.
- **Protocol-5 sandbox with Git descriptors:** `GitUnsupported` says the core and sandbox must both be updated to
  protocol 6 before using a connected Git provider. A `/status` transport failure/timeout keeps the existing ordinary
  sandbox-unavailable behavior and no run request follows.
- **Upstream dial, DNS, TLS, timeout:** fixed bad-gateway/unreachable behavior, with only exception type and existing
  non-sensitive workspace metadata logged. On the broker path an `OK` host row means the request was admitted and
  signed, not that upstream was reached; an upstream failure can therefore have that row alongside its HTTP 502.
- **Upstream Git status:** returned without rewriting the provider's Git payload or inventing success/failure detail.
- **Cancellation or truncation:** the connection aborts; no complete response is claimed. A cancellation before
  `Open` still calls `Refuse`, so a dialling cut is recorded. `ConnectionRevoked` maps to `GitUnavailable`, never
  `NoCommand`.

The model's Network line retains its existing host/port/verdict form. Repository and account audit details do not get
added to that line.

## Credential-use audit

Reuse `EgressRecord`, `NetworkUse`, `NetworkUseStore`, the existing authorized endpoint, and Settings → Network
activity. Do not add a parallel audit database or retention path.

Add an optional/default-empty Git-use list to the in-memory record and persisted `NetworkUse`. An entry holds:

```text
provider kind
connection id
account login
owner/repository
operation: fetch | push
brokered request count
```

Entries aggregate repeated requests for the same connection, repository, and operation. At most 32 entries are kept
per command; an explicit overflow count records how many additional entries were omitted. Existing host rows, byte
counts, and refusals remain independent.

An entry means **the broker attempted a credentialed request**. It does not mean GitHub accepted every ref, a push
completed, or the working tree is valid. Git's own answer is the authority for those outcomes.

Repository names and account logins are stored only in `NetworkUse`, under the command result's scope and tags, and
returned only through its existing current-org/visibility checks. They never appear in console logs, spans,
Wolverine messages, or the Network line. The 30-day retention and chat/room deletion paths apply unchanged. Old
`NetworkUse` JSON reads with an empty list and zero overflow.

The Network activity page adds a line such as:

```text
GitHub · jeffcj · push · owner/repository · 2 brokered requests
```

It shows an explicit overflow line when entries were omitted and updates the page description: host/byte history never
claimed content, and now Git credential-use metadata is also kept under the same rules. No token or token suffix is
shown.

## Component map for the implementation

Names can follow the existing file layout, but responsibilities stay separated:

- `Meshstead.Abstractions/Connections`: the narrow Git provider descriptor/authentication enum;
- `Meshstead.Plugins.GitHub`: the shipped provider plugin and PAT check;
- `Meshstead.Tools/Git`: provider catalog, lease resolution, smart-request parsing/classification, broker streaming,
  and Git-use records;
- `Meshstead.Tools/Egress`: pending leases, admission of the special HTTP case, revocation/cuts, and bounded audit
  projection;
- `Meshstead.SandboxProtocol`: additive protocol-6 transport contracts;
- `Meshstead.Sandbox` and both backend exec paths: validated fixed environment construction only;
- `Meshstead.Web/Connections`: three generic Git-connection endpoints and ids-only revocation messages;
- `web/src/features/settings`: provider-neutral connection page/API and Network activity additions;
- `docs/testing.md` only if a genuinely new testing convention emerges (none is expected); README and the roadmap for
  the behavior and rollout.

The container backend's golden Docker calls do not change. A golden diff here means stop and explain, not regenerate.

## Verification

All new rule-stating tests follow `docs/testing.md`: real endpoint/handler/store for business rules, pure unit tests for
parsers, and RED evidence under the production mutation each security/privacy/persistence/concurrency row names.
Absence claims use a real act and the house absence assertion, never an act that failed before it could do anything.

### Pure and wire tests

- Descriptor validation and exact non-secret environment generation, including multiple-provider numbering and
  duplicate/shape refusal.
- Real Git probe in the runtime image proving the remote stored in `.git/config` remains HTTPS; the real-KVM contract
  proves the same guest-side behavior rather than relying on the host's Git version.
- Every allowlist row and a rejection for host, port, method, path, service, query, content type, userinfo, encoded
  separators, dot segments, upgrades, cookies, and caller-supplied auth.
- Content-Length, chunked, conflicting framing, early EOF, `Expect: 100-continue`, a pipelined second request,
  redirects, and truncated responses.
- Protocol-6 JSON with the optional field absent and present.
- Historical `NetworkUse` JSON without Git fields.

### Core and connection integration

- Real endpoints and Marten: connect, invalid PAT, list, replace, remove, reconnect, cross-person 404/403, anonymous
  refusal, and one-commit connection/blob ownership.
- No response, record/request's printed form, log, span, event, or tracked envelope contains the entered token,
  `login:token`, or the derived Basic base64 value. Request objects are never logged.
- Real `EgressListener` and broker against a loopback TLS smart-Git server that requires an exact Basic credential.
  Test-only transport edges map the provider to that server and trust its test certificate; production address and
  certificate floors are not widened.
- The server requiring the credential proves a private read cannot pass anonymously. Disallowed requests receive no
  credential; off-provider redirects receive none.
- Revocation before lease arrival, during resolution, during dial, mid-request, mid-response, and on replacement. A
  control row proves the connection works before the cut.
- Concurrent windows with the same connection work; different connections, or one window without that lease, refuse
  with `GitAmbiguous`. No row depends on machine speed: test gates hold the windows open deterministically.
- Git-use audit keeps the command's exact scope/tags, has no special admin arm, caps entries honestly, and inherits
  deletion/retention.

### Real Git on both backends

Run the actual Git executable through the real forwarder/socket path and the real broker, against a loopback TLS
smart-HTTP fixture backed by a real Git repository and `git http-backend`:

1. Clone a credential-required private fixture.
2. Commit locally and push.
3. Fetch and pull into a second clone and verify the new commit.
4. Exercise protocol v2, chunked framing, a gzipped upload-pack negotiation over 1 KiB, and a multi-megabyte pack;
   pass `HTTP_CONTENT_ENCODING` to `git http-backend`. Raw-socket broker tests own `100-continue` unless the image's
   real Git is observed to emit it.
5. Assert the token, `login:token`, and derived Basic base64 value are absent from `RunRequest`, guest
   argv/environment, workspace files, stdout/stderr, proxy/core logs, and captured spans.
6. Control rows prove public anonymous cloning without a connection, ordinary CONNECT behavior, refusal of unrelated
   plain HTTP, and a truncated upstream response becoming a real Git/curl error through the sandbox relay rather than
   a clean complete response.
7. Run the container and real-KVM microVM suites with their documented environment-conditional skips. The CGI fixture
   passes both `HTTP_CONTENT_ENCODING` and `GIT_PROTOCOL`; protocol-v2 evidence is the backend receiving
   `GIT_PROTOCOL=version=2`, not just a client header. Missing Git/http-backend test prerequisites fail the fixture,
   never become a KVM skip.

A synthetic provider harness alone is not sufficient to claim compatibility with GitHub.

### UI

- Component tests cover token entry/clearing, validation failure, connected state, replacement, removal, provider-help
  rendering, and no secret in rendered state.
- Network activity tests cover fetch/use lines, overflow, historical rows, and visibility-safe text.
- A real Playwright pass covers the Settings connection flow and Network activity rendering with browser `page.route`
  API fixtures as the test provider edge. Real endpoint/PAT validation stays in Alba; no production-only e2e hook,
  real GitHub token, or embedded credential is added.

### Required mutation scenarios

At minimum, record RED and verified restoration for:

1. signing a disallowed path or host;
2. forwarding a workspace Authorization/Cookie/Host header;
3. accepting ambiguous body framing or a pipelined second request;
4. treating a truncated response as complete;
5. omitting the revocation tombstone or failing to cut a live stream;
6. sending the token in `RunRequest`, argv, environment, a log, or a persisted record;
7. dropping the audit row's visibility labels or its overflow indication;
8. letting a protocol-5/6 mixed deployment count as broker-capable;
9. selecting the newest window's lease instead of requiring the same lease on every open window;
10. changing anonymous/no-connection or ordinary CONNECT behavior.

## Rollout and live acceptance

- Merge only after independent review by a stronger reviewer, with the security boundary, concurrency, persistence,
  and Wolverine/Marten idiom reviewed explicitly.
- Run the full exact-revision backend/frontend gate and the real-UI gate for the UI changes.
- Deploy core and sandbox together using the documented backup/rollback routine. No host change, reboot, runtime-image
  rebuild, CA, or golden change is part of the rollout.
- Existing connections and network history require no data migration. The KEK and backup rules are unchanged.
- Update README with setup, token-scope and shared-workspace responsibility, supported operations/exclusions
  (including LFS being refused while connected and `sudo git` losing the process-local Git environment), audit meaning,
  and lockstep deployment.
- After deploy, use a disposable private GitHub repository and a PAT entered directly into Settings, never chat or an
  agent transcript:
  1. connect GitHub;
  2. clone privately through a real agent turn;
  3. commit and push;
  4. fetch/pull into another local clone;
  5. inspect Network activity;
  6. remove the connection and verify the private operation no longer works;
  7. verify an ordinary public clone still works.
- Revoke the disposable PAT at GitHub after the check. If real GitHub differs from the fixture, stop and fix; do not
  claim live compatibility from the harness.

Roadmap item 5 is marked done only after the real GitHub acceptance above and the deployed revision is recorded under
Live. The entire implementation plan receives a separate critical Claude Code plan review before implementation
starts.

## What this design deliberately avoids adding

A proxy CA, generic secret environment, generic credentialed-run mode, repository ACL, per-push card, parallel audit
store, plugin loader, host Git process, host mount, new machine profile, or microVM-only path. Each was either
unnecessary for the requested result or already has a narrower existing primitive to reuse.
