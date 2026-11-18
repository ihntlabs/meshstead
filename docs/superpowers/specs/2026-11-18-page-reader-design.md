# Page reader: a second way to read a page that refuses web_fetch

Status: design proposal, revision 2. Docs only. On `origin/dev` 46d26ec. No key was created or used, and no provider was
called. Revision 2 applies review 1 (`.superpowers/sdd/page-reader/review-1.md`, "sound with changes") with the
coordinator's rulings. Section 10 lists what changed and what was not verified.

---

## 0. The problem, and the answer in one paragraph

`web_fetch` says who it is (`Meshstead-web_fetch/1.0`, `Tools/BuiltIn/WebFetchTool.cs:301`). Some large news sites refuse
it. `www.npr.org`'s CDN drops the connection: HTTP/2 fails at once with `INTERNAL_ERROR`, and HTTP/1.1 (which `web_fetch`
uses, `:298-299`) connects and then never answers. `apnews.com` answers 403. An honest
`Mozilla/5.0 (compatible; Meshstead-web_fetch/1.0; +url)` is refused the same way. **Meshstead does not pretend to be a
browser.**

**The answer:** when an admin has set up a **page reader** (a provider that reads the page on its own side and sends back
its text), `web_fetch` hands a refused address to it once, by itself, and says so in its result. The model sees no new
tool. The reader is sent only an address that `web_fetch` has already cleared, with its fragment removed, and that no
admin-allowed LAN host touched. Its text is outside content, like a page. The first reader is **Exa's `/contents`**,
provided Task 0's probe shows it can read the two sites above. A real browser in the workspace (`agent-browser`) is a
separate path (section 7).

## 1. Decided

**Taken by the owner (2026-11-18):**
1. A provider extractor is the second way to read a page, as Hermes's web plugins do.
2. A real browser in the workspace is also wanted, on the desktop-for-agents ladder. This doc says only how the two relate.
3. Meshstead never impersonates a browser. A provider's own identity is the provider's.
4. Brave stays the search service. The reader is a different job, with its own setting and key.
5. The browser is not gated on outside-content marking (Cut 4 stands). Hermes is the guide.
6. Triggers are only 403, or the site accepted the connection and then closed it or never answered. 401, 429, 451 and
   TLS failures are not triggers.

**This design's defaults, settled in review:**
1. **One primitive: `web_fetch`.** No `web_read` tool and no parameter. The fallback is in `FetchCoreAsync`, once
   (`:277`), so both `InvokeAsync` (`:248`) and `FetchAsync` (`:268`, jobs and `job_check`) get it.
2. **Never used first or on a guess.** It is not used for a page that loaded with no text either: JavaScript-only pages
   are the browser's.
3. **Off until an admin chooses a reader** on the Providers page.
4. **The same in every room and in jobs,** as search is. No card, no standing key, no approval kind.
5. **Two paths, not "reader kinds":** `web_fetch` in the core (direct, then the reader), and the browser in a person's
   own workspace through `terminal`.
6. **No freshness parameter is sent to Exa.** The result says whether the text is a live read or Exa's stored copy
   (section 2.3).

## 2. The seam

### 2.1 What the model sees

`web_fetch`'s description, schema and flags stay as they are (`:147-157`). A read through the reader starts with one line
(section 5) saying which service read it, and whether the text is a live read or a stored copy. That line is the only
place the person learns that a third party was used. It holds no `https?://`, so it adds no seen address.

### 2.2 The adapter contract (modelled on `ISearchProvider`)

In `Meshstead.Abstractions/Tools/PageReader.cs` (namespace `Meshstead.Tools`):

```csharp
public enum ReadFault { NeedsAdmin, Limit, Failed }
public sealed record ReadAnswer(string? Text, bool FromCopy = false, ReadFault? Fault = null);
public sealed record ReaderAccess(string? Key);                         // ToString leaves Key out
public interface IPageReader
{
    string Kind { get; }                                                 // "exa"
    Task<ReadAnswer> ReadAsync(string url, ReaderAccess access, HttpMessageInvoker http, CancellationToken ct);
}
```

- **It is given only the address,** with no fragment. It gets no `TurnContext`, query, room, person, org or agent id,
  locale or country.
- **It returns text only.** Markdown counts as text. No images, HTML or summaries are asked for.
- **Size.** It asks for at most 200,000 characters and reads at most 2 MB of decompressed bytes, as `web_fetch` does
  (`MaxBytes`, `:104`). The tool's result cap and spill apply as they do to any page.
- **Time.** All of it fits inside today's 30 s tool timeout:
  - the direct attempt waits up to 15 s for an answer (the response headers);
  - once the site has answered, its body may use the rest of the 30 s, as now;
  - the reader runs only after a refusal, which comes before any answer, and it gets 15 s.
  - Exa is sent no timeout of its own: its default is 10 s.
- **Transport.** `ReaderTransport`, like `SearchTransport`: no redirects (a key header must never follow a 3xx), no
  cookies, connect within 10 s, Exa's fixed API host only.
- **Fault mapping** (Exa's documented codes). No error body is read, kept, logged or returned.

  | Exa answers | Fault |
  |---|---|
  | 401 (key missing or invalid), 403 (team not permitted or feature disabled) | `NeedsAdmin` |
  | 402 (out of credit or over budget), 429 | `Limit` |
  | 5xx, a timeout, a connection failure, a 3xx, another 4xx, unexpected JSON, over 2 MB | `Failed` |
  | 200 whose `statuses[0].status` is `error` | `Failed` |

**The Exa adapter.** It sends `POST https://api.exa.ai/contents` with the headers `x-api-key`,
`Content-Type: application/json`, `Accept: application/json` and `User-Agent: Meshstead-page_reader/1.0`. The body is
exactly `{"urls":[<url>],"text":{"maxCharacters":200000}}`. The text comes from `results[0].text`. `FromCopy` is true when
`statuses[0].source` is `cached`, and false when it is `crawled`.

### 2.3 The stored copy, news and job checks

Exa's `/contents` reference: "When omitted, cached content is used when available and pages without it are fetched
live." `0` forces a live read, `-1` always uses the copy, and `1` to `720` accepts a copy that many hours old. Exa's
copy is gathered by its crawler, `ExaSearchBot`, which "respects the Robots Exclusion Protocol". So a copy is what a site
let Exa's crawler keep.

What this means, plainly:
- **"Read the news every morning"** may get a front page of unknown age. The success line says "stored copy, which may
  be older than the page is now", so the person and the model know.
- **A `job_check` watching a page for a change** sees Exa's refresh schedule, not the site's, whenever it gets the copy.
  A change shows up late, or two runs show the same copy. Nothing is made up: the check reports what the copy says.
- **Why no freshness parameter.** For a site that drops live automated readers, the copy is the likeliest way to read
  it at all. Forcing a live read would turn a stale page into no page. Task 0 records `source` for each site, with and
  without `maxAgeHours: 0`. If a live read gets through both sites, a later change may send `maxAgeHours: 1`. Until then
  the default stands, and the line tells the truth.

### 2.4 Where it lives

| Piece | Where | Like |
|---|---|---|
| `IPageReader`, `ReadAnswer`, `ReaderAccess` | Abstractions | `Search.cs` |
| `ExaReader`, `ReaderTransport` | `Tools/Reader/` | `BraveSearch`, `SearchTransport` |
| `ReaderSetting` (one per org: `Kind`, `ProtectedKey`, `KeyLast4`, `UpdatedAt`, `UpdatedBy`) | Core; joins `OwnDocuments` | `SearchSetting` |
| `ReaderKeySecret : IKnownSecrets` | Tools | `SearchKeySecret` |
| `GET` / `PUT /api/admin/reader` | Web/Admin | `AdminSearch`, `PutSearch` |
| The fallback | `WebFetchTool.FetchCoreAsync` | |

`GuardedConnector` does not change. The allow-list check (`NormaliseHost` plus the set, `GuardedConnector.cs:119`) is
exposed through `IWebFetchTransport`, read from the same `WebFetchOptions.AllowHosts`.

## 3. Privacy and guard rules

### 3.1 What leaves the install

The page's address goes to Exa, a third party. A direct `web_fetch` tells only the site. Nothing else goes with it.

**Accepted risk: capability links.** `KeyShapes` catches known key prefixes and every held secret. It does not catch a
magic-login link, a password-reset link, an unlisted-document link or a `?token=`. If such a site answers 403, the whole
address goes to Exa, and Exa opens it. No query-string rule is added. It would be a heuristic list. The address has
already gone to the model provider. In a private chat it is the owner's own link. Hermes has no such rule either. The
admin card says Exa may keep the address.

### 3.2 When the reader may be used (the floor)

The reader is tried only when **all** of these hold.
1. **The address passed every check `web_fetch` makes before it sends anything:**
   - a full http or https address of at most 2,048 characters;
   - nothing that `KeyShapes.Carries`: the key shapes, and every held secret, which now includes the reader's own key
     through `ReaderKeySecret`;
   - the seen-address rule or an approved card.

   If the held secrets can't be listed, nothing is sent anywhere, as now (`:217-221`).
2. **It has no user name or password** (`Uri.UserInfo` is empty). Hermes refuses these too.
3. **A response came back, or the site closed or stalled after accepting the connection, and no hop's host is in
   `AllowHosts`.** That includes the asked-for host. Every hop `web_fetch` dialled is checked, each host normalised as the
   connector normalises it. The guard passes a host for exactly two reasons: every address it resolved to is public, or
   the host is in `AllowHosts`. So with no hop allowed, every hop resolved to public addresses for us. A LAN name, a
   private or loopback address, a name with no address and a floor refusal all end in `FetchRefusedException` before any
   response, and never reach the reader. An admin-allowed LAN host never does either, even when it redirects to a public
   site that refuses.
4. **The site refused, in one of three ways:**
   - status **403**;
   - the site closed the connection before answering: `HttpRequestError.ResponseEnded`;
   - no answer within 15 s, after the connection was opened. That is the 15 s wait running out before the response
     headers arrived, while the handler's own 10 s connect timeout did not fire.

   Nothing else triggers it, including:
   - 401, 429, 451, a 404 or a 5xx;
   - a TLS failure (`SecureConnectionError`: a bad or expired certificate is not a refusal of robots);
   - a failed connect (`ConnectionError`, or the connect timeout), or a name that can't be found (`NameResolutionError`);
   - content that isn't text, a redirect off an approved host, or too many redirects.
5. **A reader is set up for the org,** and its key can be decrypted.

**What is sent:** the asked-for address, normalized by `UrlText.Normalize` with its **fragment removed**
(`GetLeftPart(UriPartial.Query)`). A direct fetch never sends a fragment, and fragments are where client-only secrets
live: a share link's key after `#`, or an `#access_token=`. The reader is never sent a redirect target.

**DNS on the provider's side** is the provider's own concern. Exa resolves the name on its own network and may reach a
different address than we did. Nothing of ours is reachable from there, and what comes back is outside content either
way. A name that resolves to the LAN for us is never sent, and that is the part we own. Hermes does the same.

### 3.3 What comes back

- **It is outside content,** as a page is. `web_fetch` declares `BringsOutsideContent` (`:157`), so a reply that read
  through the reader marks the chat (authority §3.4). That reply cannot set up a job, and it asks before saving a skill.
  A reader failure carries only our own sentence, and is marked as `web_fetch`'s failures already are (`:250`).
- **Its addresses count as seen** (`ProvidesAddresses` stays true). The text is treated as a plain-text page, with no
  shaping: a page's text may hold any address already.
- **Visibility** is the room's (`:228`).

### 3.4 Rooms, approvals, jobs

- **Shared rooms:** the same as private chats. The reader runs only on an address that the room's rules already let
  `web_fetch` send. In a marked shared-room chat, an address the agent wrote itself still needs "allow this reply" for
  its site (authority §3.4). **An address another member typed can reach Exa on someone else's turn,** as it can reach
  the site. That adds one admin-chosen recipient, as a search query does.
- **The composed-address card** gains one static clause (section 5).
- **Always allow and yolo:** unchanged. They decide whether `web_fetch` may send the address, and the reader adds no key.
- **Jobs:** a job's turn and `job_check` use the reader with no card. A job runs at most every 5 minutes
  (`JobLimits.Floor`), so one job makes at most 288 reads a day, about $0.29 at Exa's price. Exa's own budget and the
  `Limit` sentence are the cap. No cap of ours is added.
- **The sandbox** gets neither the reader nor its key.

### 3.5 Admin, key, audit and logs

- The reader is turned on and off, and its key is set, **only on the Providers page**, by an admin. The card sits under
  "Web search". A key never goes in a chat, a tool argument or a config file.
- The key is encrypted as model and search keys are (`ISecretProtector`). It is never returned, never in a `ToString`,
  and never logged. `ReaderKeySecret` makes `web_fetch` refuse an address that carries the key, and scrubs it from call
  arguments.
- There is **no audit row**, as for search. `UpdatedAt` and `UpdatedBy` say who changed it and when.
- **Logs** hold the call id, the reader kind, the site's host, Exa's status code, `cached` or `crawled`, and the text
  length. They never hold the full address, the key or any body.

### 3.6 Honest identity

We send `Meshstead-web_fetch/1.0` to sites and `Meshstead-page_reader/1.0` to Exa. We never set a browser user agent, and
we never ask a provider to look like a browser. Exa's live reads go out as
`Mozilla/5.0 (compatible; ExaUser/1.0; +https://exauser.crawler.exa.ai)`, signed with Web Bot Auth (RFC 9421), "Only when
a user asks for a page". Exa says robots.txt "may not apply" to them. A stored copy came from `ExaSearchBot`, which obeys
robots.txt. That is asking someone else who is allowed in. The card says all of this.

## 4. The providers compared

Read 2026-11-18 from each provider's public docs, pricing page, terms and privacy policy, and checked again in review.
Nothing was signed up for or called.

| | **Exa** `/contents` | **Firecrawl** `/v2/scrape` | **Tavily** `/extract` | **Brave** |
|---|---|---|---|---|
| Reads a given address | Yes | Yes | Yes | **No.** Web Search, LLM Context, Local and Rich all take a query |
| One key for search and reading | Yes | Yes | Yes | Search only |
| Price, free tier | Text $1 per 1,000 pages. $10 of credit, reset monthly, no card | 1 credit per page. 1,000 credits a month free | 1 credit per 5 basic reads. 1,000 credits a month free | |
| What comes back | `text`; `statuses[]` with `source` (`cached` or `crawled`) | `markdown`; answers from a copy by default (`maxAge` 2 days) | `raw_content`, `failed_results` | |
| What it may do with the address | A perpetual licence to store, use and publish inputs (terms §1.2(c)). Its privacy policy (29 Jun 2026) allows training on query data, with no retention period. ZDR is Enterprise only, $12,000 a year | ZDR on request | A perpetual licence (§9.2); training (§6.5, terms of 4 May 2026) | |
| Identity | A named, signed agent: `ExaUser` for live reads, `ExaSearchBot` for the copy | `FirecrawlAgent` is a robots.txt token only; `proxy: auto` retries through "enhanced proxies" | Its search crawler "does not advertise a differentiated user agent" | |
| Self-host | No | Yes, AGPL-3.0 | No | |

**Recommendation: Exa first, if Task 0's probe shows it reads both sites.** The reason is identity. Exa names and signs
its fetcher, and its copy obeys robots.txt. On what they may do with what is sent, Exa's terms are no kinder than
Tavily's. **Tavily is not shipped,** because its crawler does not identify itself. **Firecrawl comes second, if ever.**
Self-hosting it keeps addresses inside the org, but it would then fetch from our own network and need the egress
floors. Its `auto` proxy also needs a ruling of its own. **Brave** has no reader.

## 5. Copy

Every new sentence a person or the model reads. A task may not invent another without adding it here.

| Where | Text |
|---|---|
| `web_fetch`: no answer after connecting (replaces "didn't answer within 30 seconds" for this case) | {host} accepted the connection but never answered, which usually means it blocks automated readers. |
| `web_fetch`: closed before answering | {host} closed the connection without answering, which usually means it blocks automated readers. |
| `web_fetch`: 403 | {host} refused web_fetch (status 403). Sites often refuse automated readers. |
| `web_fetch`: connect failed or timed out | web_fetch couldn't reach {host}: the connection failed. |
| `web_fetch`: bad certificate | web_fetch couldn't open a secure connection to {host}: its certificate wasn't accepted. |
| Hint after the first three, while no reader is set up | An admin can set up a page reader on the Providers page to read pages like this one. |
| Job check, a site that refuses with 403 (Task B) | {host} answered with status 403. The check shows the status, as it did before Task A, and never "can't fetch its address". A job check's other failures are unchanged. |
| Success, live read (first line) | [Read through the page reader (Exa), because {host} refuses automated readers.] |
| Success, stored copy (first line) | [Read from the page reader's stored copy (Exa), because {host} refuses automated readers. The copy may be older than the page is now.] |
| `NeedsAdmin` (and a key that can't be decrypted) | {host} refused web_fetch, and the page reader can't be used. An admin needs to check it on the Providers page. |
| `Limit` | {host} refused web_fetch, and the page reader's limit has been reached for now. Try again later. |
| `Failed` | {host} refused web_fetch, and the page reader couldn't read the page either. |
| Composed-address card reason | The agent wrote this address itself; it did not come from you or from a page it read. Fetching it sends the whole address to that site (and to the page reader, if one is set up and the site refuses): |
| Card title · description | Page reader · When a site refuses web_fetch, an agent can still read the page through a reader service. Off until a service is chosen here. |
| Card notice (Exa) | When a site refuses web_fetch, the page's address is sent to Exa, without the part after #. Exa sends back the page's text. It either reads the page just now under its own name, ExaUser, or uses a copy its crawler stored earlier, which may be older. Exa says robots.txt may not apply to a read a person asked for. It never reads as Meshstead or as a browser. Nothing else is sent with the address. Exa may keep the address and use it to improve its service. |
| Select · options | Service · Off · Exa |
| Key field · help · placeholder | API key · From the Exa dashboard. · •••• {last4} |
| Toasts | Page reader saved. · Page reader turned off. |
| 400s | Choose Exa or off. · Exa needs an API key. · A key is at least 8 characters. · A key holds only letters, digits and symbols, with no spaces. |
| Release note | Page reader: when a site refuses web_fetch, it can read the page through Exa, with a key from Exa. Off until an admin chooses it. The admin page says the address is sent to Exa, and that Exa may keep it. |

## 6. Testing

House rules (`docs/testing.md`): specs for rules, plain facts for mechanisms, the real host and store, and stand-ins only
at the edges. A new `TestReader` replaces `IReaderTransport`, as `TestSearch` does. **A test that cannot fail on the bug it
is named for is a finding, not a nit.** About 15 rows.

**Floors (full proof; T3 re-runs each mutation):**

| Row | Mutation that turns it red |
|---|---|
| `[Theory] an_address_the_guard_or_an_admin_allowed_host_touched_never_reaches_the_reader`, with three rows: a private address the guard refused; an admin-allowed host answering 403; an admin-allowed host redirecting to a public site that answers 403 | Fall back on any failure (the first row); skip the allow-list check (the second); check only the last hop (the third) |
| `an_address_carrying_a_key_or_a_held_secret_never_reaches_the_reader` (the reader's own key among them) | Skip `Carries` on the reader path; don't register `ReaderKeySecret` |
| `an_address_with_a_name_and_password_never_reaches_the_reader` | Drop the `UserInfo` check |
| `a_bad_certificate_never_reaches_the_reader` | Treat every failure after connecting as a refusal |
| `the_reader_is_sent_exactly_the_address_without_its_fragment_the_key_and_fixed_fields` (Core; nothing about who asked) | Keep the fragment; add a header; send the redirect target |
| `the_reader_key_is_never_returned_stored_in_the_clear_or_logged` (the GET, the raw row, `CapturedLogs` across a PUT, a read and a failure) | Return `ProtectedKey`; log the key |
| `a_providers_error_body_is_never_in_the_answer_or_the_log` | Quote the body |

**Plain code (sampled proofs):**
- `[Theory] only_a_403_a_close_or_a_silence_falls_back`. Its rows: 403, closed and silent fall back; 401, 429, 404, 500
  and a connect timeout don't. Mutation: add 429 to the trigger, and its row goes red.
- `[Theory] each_reader_fault_reaches_the_model_as_its_sentence`. Its rows are Exa's 401, 403, 402, 429 and 500, and a
  page error.
- `a_read_from_exas_copy_says_it_is_a_stored_copy`, and its control, a `crawled` read. Mutation: ignore `source`.
- `a_silent_site_gets_the_blocks_automated_readers_sentence`, and its control, a connect timeout (`TestClock`).
- `with_no_reader_set_a_refusal_carries_the_hint`.
- `a_reply_that_read_through_the_reader_cannot_set_up_a_job`. This is one sample with no proof: the mark belongs to the
  tool's definition, and no reader code can remove it.
- Admin routes: `an_empty_key_keeps_the_stored_one`, `off_deletes_the_setting`, a bad-body theory, plus the route tables
  and `NotBodyTests`.
- `ReaderTransport`'s handler follows no redirect and keeps no cookie.

**Deleted as unable to fail:** a row that composed addresses reach the reader only after their card (the fallback runs
inside `InvokeAsync`, after approval, and the existing composed-address tests cover it), and a separate `job_check` row
(the fallback is in `FetchCoreAsync`, which both paths share). No test reaches a real provider.

## 7. Hermes parity, and the workspace browser

**Hermes.** Hermes's `web_extract` sends every address to its provider. Before sending, it checks for key prefixes, does a
local SSRF check, applies its site policy and refuses user info. It asks for no approval and sets no mark. Meshstead adds
a direct-first step, so an address goes to a third party only after the site refused. It also strips the fragment and
marks the result as outside content. For "read this news page" this is parity, once a reader is set up.

**The browser is a separate path.** `agent-browser` (`vercel-labs/agent-browser`, Apache-2.0, v0.43.0) is a Rust CLI whose
daemon drives Chrome for Testing over the DevTools Protocol. `snapshot` gives an accessibility tree with refs, and
`open`, `click` and `fill` act on them. Its configuration page lists `--user-agent`, a proxy taken from `HTTP_PROXY`, and
Xvfb started by itself for headed mode. It belongs in a person's own networked workspace and is driven through
`terminal`. It is not a reader behind `web_fetch`, for three reasons:
- it exists only there, and not in shared rooms or jobs;
- it would make the core depend on the sandbox;
- its value is clicking and testing, not reading.

The page reaches it through the egress guard, and the address goes to no third party.

> **Accepted risk (owner, 2026-11-18).** A page the browser reads can try to steer the agent, as a page read with `curl`
> already can (one-workspace plan, Cut 4). The browser runs only in a person's own private workspace. There, the limits
> are the ones a private chat already has, and nothing is added for the browser: it is the owner's dial, as in Hermes,
> which asks nothing and marks nothing when its browser reads a page. The recorded cost is Cut 4's, unchanged: a skill
> or job saved in such a reply gets no card, and a skill saved that way can later be used in a shared room.

**Floors that still hold for the browser:**
- No platform secret is in a container, and the egress gate refuses a name that carries a key.
- The egress gate refuses private, loopback, metadata and the core's own addresses, as `GuardedConnector` does.
- Shared rooms and a job's scratch have no network.
- A private chat's approval and send rules stay as they are.
- **Honest identity:** the image and the shipped `agent-browser` skill set no `--user-agent`, install no stealth plugin,
  and configure no cloud browser provider. Those providers sell stealth and proxies, and they would send pages to a
  third party.

A browser saying it is that browser is not impersonation. **Before the CLI goes into the image,** check that its default
headless user agent is Chrome's own (believed to say `HeadlessChrome`) and that the CLI does not rewrite it by default.

**What carries over from the reader to the browser:** the honest-identity rule and the plain failure sentences. The
address floors are the same floors, held in the egress gate. **What doesn't:** `IPageReader`, the trigger, the key and
the card.

## 8. Open questions for the owner

1. **Exa first?** Default: yes, if Task 0 shows it reads both sites, live or from its copy. If it reads neither, this
   design stops and comes back with the probe's numbers. Nothing will have been built.

## 9. Slices, models and estimate

Each task is one PR to `dev` from a fresh worktree, ships alone, and leaves the app working. Tests come first, with named
mutation proofs. Every PR gets an Opus review. B also gets a T3 deep review that re-runs its full proofs.

| Task | What | Model | Size |
|---|---|---|---|
| 0 | **The live probe, first.** The coordinator runs it on APPSVR2. The owner supplies the key out of band | Opus (coordinator) | Minutes |
| A | `web_fetch`'s sentences (section 5, the first five rows), from `HttpRequestError` and the 15 s answer wait. Useful with no reader | Sonnet | S |
| B | `IPageReader`, `ExaReader`, `ReaderTransport` and the fallback in `FetchCoreAsync`, with every floor in 3.2, the success lines, the hint and the card clause, and what a scheduled job check shows for a refusing site (a status-only line for the 403 refusal, so a check never says its address is at fault; section 5 has a row for it) | Opus | M |
| C | `ReaderSetting`, `ReaderKeySecret`, the two routes, the Providers card (a mirror of search), the release note | Sonnet; the card can go to Pi | S |

Order: 0 → A → B → C. B and C share only `ToolsServices.cs`, so C may run beside B once A has merged.

**Task 0's probe.** The key lives in a file only the owner can read (`$EXA_KEY_FILE`, default
`~/.config/meshstead/exa-key`). The script never prints the key, never puts it on a command line, and prints no page text
beyond 20 characters:

```bash
K=${EXA_KEY_FILE:-$HOME/.config/meshstead/exa-key}; T=$(mktemp -d); trap 'rm -rf "$T"' EXIT
for u in https://www.npr.org/ https://apnews.com/; do for age in default 0; do
  jq -nc --arg u "$u" --arg a "$age" '{urls:[$u],text:{maxCharacters:2000}} + (if $a=="0" then {maxAgeHours:0} else {} end)' > "$T/b"
  code=$(curl -s -o "$T/r" -w '%{http_code}' https://api.exa.ai/contents -H @<(printf 'x-api-key: %s\n' "$(cat "$K")") \
    -H 'Content-Type: application/json' --data-binary @"$T/b")
  printf '%s age=%s http=%s ' "$u" "$age" "$code"
  jq -c '{s:.statuses[0].status, src:.statuses[0].source, tag:.statuses[0].error.tag, site:.statuses[0].error.httpStatusCode,
          len:(.results[0].text // "" | length), head:(.results[0].text // "" | .[0:20])}' "$T/r" 2>/dev/null || echo '(not JSON)'
done; done
```

Record the date and the four lines. That settles Exa-first and the freshness choice (2.3).

**Estimate:** about one and a half days of agent time. B is the only medium task. That is about 6 new production files,
about 15 test rows, no new NuGet or npm package, and one new table (`mt_doc_readersetting`).

## 10. What changed in revision 2, and what was not verified

**Changed, from review 1 and the coordinator's rulings:**
- **The floor.** The fragment is stripped before sending (M1). "The guard dialled it as public" is replaced by "a
  response came back and no hop's host is in `AllowHosts`" (M2), and the connector marks are deleted. Provider-side DNS
  is stated as the provider's concern.
- **The triggers** are 403, close and silence, read through `HttpRequestError`. 401, 429, 451 and TLS failures are
  dropped (M3).
- **Exa's copy.** `source` (cached or crawled) is read and shown, and section 2.3 covers news and job checks. No
  freshness parameter is sent until the probe says otherwise (M4).
- **The probe** moves to Task 0 (M5).
- **Provider facts and copy** are corrected. Exa's terms are as permissive as Tavily's, so identity alone separates them.
  The card says that Exa may keep the address. Exa's 403 and 402 are mapped (M6).
- **Cut 4's reversal is withdrawn.** The accepted-risk paragraph and the browser floors replace it. The no-stealth,
  no-user-agent and no-cloud-provider rule is added for the shipped skill (M7).
- **Capability links** are stated as an accepted risk.
- **Simplified.** The fallback is in one place. The timeouts are 15 + 15 s inside the existing 30 s. Six fault
  sentences become three. `SiteStatus`, `livecrawlTimeout` and the exit-checklist line are deleted.
- **Fewer tasks and tests.** Seven tasks become four. Three tests that could not fail are deleted or demoted, and the
  redirect-through-`AllowHosts` and bad-certificate rows are added. Open questions 2 to 4 are settled.

**Not verified:**
- Whether Exa reads `www.npr.org` and `apnews.com`, live or from its copy. Task 0 checks this.
- Whether an address sent to `/contents` counts as "User Input" or "Query Data" in Exa's terms. This design reads it as
  covered.
- Whether a page Exa reads live for one customer enters its shared copy. If it does, the capability-link risk in 3.1
  would need a floor.
- **The certificate sentence may blame the wrong thing.** `HttpRequestError.SecureConnectionError` covers any failed secure
  connection (a protocol or cipher mismatch, or a peer that hangs up mid-handshake, as a blocking CDN might), not only a bad
  certificate. The sentence in section 5 still says "its certificate wasn't accepted". Task A follows the spec as written.
- That the handler's connect timeout surfaces as `HttpRequestError.ConnectionError` and never as the 15 s wait. The
  connect-timeout control row in section 6 pins it.
- Firecrawl's user agent on a single scrape, and Tavily Extract's.
- **`agent-browser`:** whether its headless user agent is Chrome's own; the user agent of its Chrome-less `read`; its
  size and memory in our image; whether the CDN in section 0 lets headless Chrome through.
- **Hindsight** was not searched, because its tools weren't available.

**Not built:**
- a `web_read` tool or a `reader` parameter;
- "reader kinds";
- an offer filter, or provider capability flags;
- several readers at once, or a chain of them;
- a cache, or a per-room reader;
- an audit row per read;
- a new approval kind;
- a prompt line;
- a browser-like user agent;
- a Brave or Exa search adapter;
- a mark-chats-that-browsed setting;
- a query-string heuristic for capability links.

`ReaderAccess` and `ReaderKeySecret` are not merged with their search twins: merging would rename shipped code for a few
lines.
