# Meshstead: `gh` in the workspace, signed by the core (design)

Status: approved by the owner, 2026-11-24 (PR #191); built (PR #193) and deployed 2026-11-24 (deploy 20); the real-GitHub run is left. Builds on
`2026-11-23-credential-brokered-git-design.md` ("the Git design"), whose rules hold unless this page changes one.

## Why

An agent can clone, commit and push with the speaker's GitHub connection. It cannot finish the job: open a pull request, see
whether the checks passed, read the review, answer it, merge. The owner wants agents not limited to a few fixed operations there.

## Owner rulings

1. Agents should not be limited in what they can do on GitHub. (2026-11-24; this replaces the proposal of a few fixed tools.)
2. The connection's GitHub permissions are the whole scope (Git design, ruling 3). No list of allowed operations, no repository list.
3. Merging asks first. (2026-11-24)
4. The credential never enters the workspace or the model's sight (Git design).

Everything else below is the author's call, for the owner to correct.

## Goals

1. `gh` works in a workspace as documented, for what the token allows, including log downloads and release uploads.
2. Scripts and other tools can use the same signed route.
3. The same people may use it, at the same moments, as may push today; cutting the connection cuts it.
4. Commits made by a connected speaker's command carry that speaker's GitHub identity.
5. An agent with no connection is told where the person connects, and is not led to ask for a token in chat.

## Not goals

Repository or operation limits in Meshstead; other providers; GitHub Apps or device sign-in; Git LFS; GitHub Packages and
`ghcr.io`; SSH; `gh codespace`; opening a pull request by itself after a push; reading or rewriting GitHub's request bodies;
any per-install certificate authority or TLS interception.

It fails if a real token can be read in a workspace, if a signed request can reach a host that is not the provider's, or if
anonymous Git and ordinary network access change for anyone.

## Approaches considered

| | Trade-off |
|---|---|
| A. A few GitHub tools in the core | Narrow and easy to show on a card; only does what we build. Rejected by ruling 1 |
| **B. `gh`, signed by the core** | Full use with a tool models know; any process in the workspace can do what the token allows while the command runs. **Picked** |
| C. Only give the agent a "create pull request" link | Nearly free; no checks, reviews or replies |
| D. Put the token in the workspace | Simplest; any package or hook could read it and keep it. Breaks ruling 4 |
| E. TLS interception with a per-install CA | Works for every client; new key storage and trust setup. Already rejected by the Git design |

## What was probed

With `gh` 2.63.2 and 2.105.0 (checksum verified) against a fake server, with a dummy token and a dead proxy, so nothing reached
GitHub:

- `gh` with `http_unix_socket` set sends plain HTTP over that socket: an ordinary path, `Host: api.github.com`, HTTP/1.1,
  `Connection: close`, one request per connection. This holds for REST and GraphQL: listing and opening pull requests, issues,
  Actions runs.
- It needs some token to be set, and sends it as `Authorization: token <it>`.
- On a redirect to another host it uses the same socket with that host's name, and drops `Authorization`.
- A release upload goes to `Host: uploads.github.com` over the same socket, with the header.
- It works with a read-only config folder.

NOT probed: real GitHub, a workspace, a shared room, large uploads, checks with a real token.

## Design

### Two ways in, one broker

1. **The `gh` socket, `/run/meshstead/egress.sock`.** A container already has it: the sandbox service makes it and it is mounted
   read-only, so a command cannot replace it. A VM gets one at the same path: the guest agent binds it before any command runs,
   as it does the port, and hands it to the forwarder, which relays it to the same vsock address. The forwarder still reads
   nothing and decides nothing.
2. **The proxy, as Git does it.** `http://api.github.com:443/...` through the proxy. This is for scripts: `curl` needs no
   new code in the workspace, once the core signs these hosts.

The sandbox service frames one more form: a path (`GET /user HTTP/1.1`) with exactly one `Host` header that is a plain host with
no port or `:443`. It becomes the existing kind (plain HTTP) for that host on port 443. Any other shape is refused as today. The
service still passes the head on unchanged and reads no body.

### Which hosts are signed

The provider descriptor gains the API hosts it signs for; GitHub's are `api.github.com` and `uploads.github.com`. They are
validated as `GitHost` is, unique across providers, and the kind's `Hosts` must hold them. The admission rule is the Git design's,
unchanged: every open window of the workspace must lease the same live connection, or the request is refused. `github.com` itself
stays Git only, so the website is never reached with a credential.

A connection's secret goes only to origins it recorded. GitHub's recorded ones today are `api.github.com` and `github.com`, so a
connection made before this signs no upload until it is connected again: the resolver offers only the API hosts among its origins.

### What is checked and sent

- HTTP/1.1; `GET`, `HEAD`, `POST`, `PUT`, `PATCH`, `DELETE`; a target on the admitted host, of printable ASCII, with no fragment,
  no userinfo, and no `.` or `..` segment, encoded or not. Anything else is refused before signing, with a fixed sentence.
- The same bounds, idle limits, one request per connection, revocation lock and signing order as Git, but its own framing rules,
  since Git's refuse ordinary API calls. Any method may have a body or none: no framing header means no body; otherwise exactly one
  valid `Content-Length` or a sole `chunked`. A `GET` may carry a content type. `Content-Encoding` as for Git. A byte after the body
  is never a second request.
- The workspace's `Authorization` is dropped, never forwarded. (Git refuses it; `gh` always sends one.) `Cookie` is refused.
  Hop-by-hop and proxy headers are dropped; other end-to-end headers pass.
- The credential is attached as Bearer from the lease, by the gate, under the same lock. Upstream is HTTPS to the canonical host,
  over the guarded transport, to public addresses only.
- The response goes back as Git's does, with two changes. A `HEAD` answer has no body, whatever framing it names. `Location` is
  rewritten to `http://{host}:443/` for any signed host when the request came through the proxy, and left as it is when it came
  through the socket (`gh` sends every host to the socket). A response with neither a length nor chunks is refused.

### Redirects

GitHub answers log and artifact downloads with a redirect to a signed address elsewhere. For an API `GET` or `HEAD`, the core
follows up to three redirects itself, each to `https` on port 443. Each hop to a host that is not signed is sent with no credential
and no workspace header but `Accept`, `Accept-Encoding` and `Range`, and passes the ordinary egress decision for that host: the
org's switch, the rate and open limits, the key-in-host rule, the address floor, and a row in the record. A hop to a signed host is
checked and signed afresh, but a chain that has left the signed hosts is never signed again: such a hop is refused. A hop counts for
its own request's commands alone, not for one that opened since, and is refused once that request is cut. (Both: owner, 2026-11-24,
after the review of Tasks 1 to 5.) A refused hop is a fixed 502. Other methods get the redirect unfollowed.

A request over the socket to any other host is refused as plain HTTP is today. One to `github.com` is admitted to the Git broker
and refused there, since Git's own rules take only the proxy's form; it is never signed.

### In the workspace

- The runtime image gains `gh`, pinned by version and checksum, and a small wrapper before it on `PATH`. Both backends get it, since
  they share the image. The container backend's frozen flags do not change unless the plan shows they must.
- A run whose window holds a provider's transport is told the signed hosts in one environment variable, built by the sandbox from
  the descriptor. The descriptor gains the hosts and the protocol becomes 7, with the Git design's check: a core of 7 does not
  send such a run to a sandbox below 7. No provider name is in the sandbox's code; GitHub's details are in the wrapper.
- The wrapper, in this order:
  1. `GH_TOKEN` or `GITHUB_TOKEN` is set by the caller: run `gh` untouched.
  2. The variable names `api.github.com`: run `gh` with one constant placeholder token and a `gh` config folder of its own under the
     command user's home, writable, made if missing and always naming the socket. A caller's ordinary `gh` settings are not used
     meanwhile. In a shared room that folder is shared like `~/.gitconfig` (owner's rooms ruling, 2026-11-18).
  3. A stored `gh` login exists, or the command needs no account (`--version`, `help`, `auth`, `config`, `alias`, `completion`): run
     `gh` untouched.
  4. Otherwise print one line and exit 4: "GitHub isn't available to this command. The person you're answering may not have
     connected it (Settings > Connections), or this message can't use it. Don't ask for a token here." It is worded for both
     cases because a run with no right to a connection and one with no connection look the same to the sandbox.
- A private `git clone` in that state ends in Git's own "could not read Username for 'https://github.com'". When a command's output
  holds that sentence for a registered provider's host and its window had no transport for it, the core adds the same line among
  its own lines above the output. Nothing in Git's configuration changes, so anonymous Git and a person's own helper work as now.

### Commit identity

A kind's check may answer a commit name and email; GitHub's are the login and `<id>+<login>@users.noreply.github.com`, from the
`GET /user` it already makes. They are kept on the connection and bound into the sealed secret when present, so an existing record
still opens. The descriptor carries them as two optional values, each one line of printable ASCII without `<` or `>`, at most 100
and 254 characters, checked by the core and again by the sandbox, which makes them two more `GIT_CONFIG_*` pairs (`user.name`,
`user.email`). With several providers the first in the catalog's order that has them wins. An unavailable connection gives none, and
one made before this gives none until connected again. They override the repository's and the global setting, so in a shared room
one person's command does not commit as another by accident; `git -c` and `GIT_AUTHOR_*` still win. An agent's name is not added.

### Cards

More rules in the danger table, each with its own id, reading the command's text as today. "Always allow" is offered as it is for
every danger rule: in a person's own workspace, never in a shared room. All four join `NeverTogether`: sharing a command with
another danger, they ask each time.

| Rule | Asks for |
|---|---|
| `gh-merge` | `gh pr merge`; `gh api` to a path ending in `/merge`, `/merge-async` or `/merges`; `gh api graphql` naming a merge mutation |
| `gh-delete` | a `gh` subcommand that deletes one thing (release, issue, run, secret, ...); `gh pr close --delete-branch`. `gh pr merge --delete-branch` is `gh-merge` alone |
| `gh-delete-repo` | `gh repo delete`; `gh repo archive`; `gh api` with `DELETE`, which may name a repository. Apart from `gh-delete` so that an "always allow" for a small delete never covers it (owner, 2026-11-24) |
| `gh-public` | making a repository public: `gh repo edit --visibility public`, `gh repo create --public`, the `gh api` form |

They are a guard against a mistake, not a wall. A script, an alias, `curl`, or a body from a file is not seen. And a plain
`git push origin main` still needs no card: GitHub's branch rules are the only thing that stops a token that can push from
changing `main`. The Connections page says so.

### What is recorded

The Git-use entry generalises: kind, connection, account, repository when the path is `/repos/{owner}/{repo}/...` (else none),
and one of `fetch`, `push`, `api-read` (`GET`, `HEAD`), `api-write` (other methods), `graphql`, and a count. No path, query or
body is kept. GraphQL is one word because the core does not read bodies. Same cap, visibility and 30 days. Old rows still read.

### Settings

The token help adds the permissions: Contents and Pull requests (read and write), Actions and Commit statuses (read), Issues
(read and write) if wanted; only the repositories the agent needs. It says that a fine-grained token cannot call GitHub's Checks
API, so `gh pr checks` may fail while `gh run` works; that a classic token with `repo` reaches every repository the account can;
and that pushing permission includes merging. Both kinds of token already pass the check; the label and the refusal sentence, which
say fine-grained only, are changed. The warning about other processes in the
workspace now says "use this connection for anything the token allows".

### The platform prompt

One sentence beside the Git one: `gh` is there, it works when the person whose message is answered has connected GitHub, checks
are read with `gh run` when `gh pr checks` is refused, and a token is never asked for in chat.

Also: the core's refusal sentences in `ConnectionAccess` tell the agent to call `ask_for_secret`, which does not exist. No tool
reaches them today. They are changed to name Settings > Connections.

## Left to the builder

The wrapper's language; the variable's name; how the broker is split so Git's classifier
and the API's are separate and share the rest; test names; whether the redirect hops reuse `EgressListener`'s dial or a client over
the same connector, as long as every check above applies.

## Proof

- Pure tests for the head parser, the host table, the target and header rules, the redirect rules and the danger rules. Each row
  is mutated to see it fail.
- Security rows with full proofs: the credential never goes to a host that is not signed (including a redirect, a `Host` that differs
  from the admitted one, and a second request on a connection); revocation between admit and sign; two people's windows; a job outside
  its owner's private room; no byte of the token anywhere in the guest, and one constant placeholder for everyone; the workspace's
  `Authorization` never forwarded.
- Both backends: real `gh` against the fixture provider: open a pull request, read one, a redirected download, an upload, a
  not-connected run, an unavailable connection. Anonymous Git unchanged.
- Real GitHub, after deploy, owner and agent together, with a disposable private repository and a new fine-grained token entered
  only in Settings: open a PR, `gh run` with logs, `gh pr checks` (record what happens), a review comment and reply, a release
  upload, a commit's identity on GitHub, the merge card denied then allowed, the connection removed. Revoke the token.

## Risks

- **Reach.** Any process that runs during a connected command can do anything the token allows, for as long as the command runs.
  The Git design accepted this for Git; this widens it to the API. The token's permissions are the control.
- **Commands read outside text.** An agent that reads a hostile issue can be talked into acting on GitHub as the person. Cards
  cover a few acts only.
- **`http_unix_socket` is a `gh` feature we do not own.** The version is pinned, and a test fails if a newer one stops using it.
- **Sandbox change.** Approving this page is an exception to the sandbox freeze. It needs a new image, and core and sandbox deploy
  together.
