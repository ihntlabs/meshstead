# Page reader: a second way to read a page that refuses web_fetch

Status: design proposal, revision 1. Docs only. On `origin/dev` 46d26ec. No key was created or used, and no provider was
called. Section 10 says what was not verified.

---

## 0. The problem, and the answer in one paragraph

`web_fetch` says who it is (`Meshstead-web_fetch/1.0`, `Tools/BuiltIn/WebFetchTool.cs:301`). Some large news sites refuse
it. One CDN drops the connection: HTTP/2 fails at once with `INTERNAL_ERROR`, and HTTP/1.1 (which `web_fetch` uses,
`:298-299`) connects and then never answers, so the tool reports a 30-second timeout. Another site answers 403. An honest
`Mozilla/5.0 (compatible; Meshstead-web_fetch/1.0; +url)` was tried and is refused the same way. **Meshstead does not
pretend to be a browser.**

**The answer:** when an admin has set up a **page reader** (a provider that reads the page on its own servers and sends
back its text), `web_fetch` hands a refused address to that reader once, by itself, and says so in its result. The model
sees no new tool. The reader is sent only an address that `web_fetch` has already cleared and found on the public
internet. Its text is outside content, exactly like a page `web_fetch` read. The first reader is **Exa's `/contents`**.
A real browser in the workspace (`agent-browser`) is a separate, later path, for pages that need JavaScript or clicks. It
is not a reader behind `web_fetch`.

## 1. Decided

**Taken by the owner (2026-11-18):**
1. A provider extractor is the second way to read a page, as Hermes's web plugins do.
2. A real browser in the workspace is also wanted, on the desktop-for-agents ladder: the `agent-browser` CLI in the
   image, then a desktop workspace with a live view, then judged approvals. This doc says only how it relates (section 7).
3. Meshstead never impersonates a browser. A provider's own identity is the provider's.
4. Brave stays the search service. The reader is a different job, with its own setting and key.

**This design's defaults (the owner can override; the open ones are in section 8):**
1. **One primitive: `web_fetch`.** No `web_read` tool, no parameter. The reader is a fallback inside `web_fetch`.
2. **It is used only when the site refused `web_fetch`, and only after the guard found the host public** (section 3.2).
   It is never used first, never because of a guess about the page, and never for an address that failed a check.
3. **Off until an admin chooses a reader** on the Providers page. With none set, `web_fetch` is unchanged except for its
   clearer sentences and one hint (section 5).
4. **Exa first** (section 4). Firecrawl is the second adapter if one is ever wanted, because it can be self-hosted.
   Tavily is not shipped. Brave has no reader product.
5. **Same in every room and in jobs.** The reader adds no card, no standing key and no approval kind. Every rule that
   decided whether `web_fetch` may send the address has already run.
6. **The workspace browser is not a reader kind.** It is two separate paths: `web_fetch` in the core (direct, then the
   reader), and the browser in a person's own workspace, driven through `terminal`.

## 2. The seam

### 2.1 What the model sees

Nothing new. `web_fetch`'s description, schema and flags stay as they are (`:147-157`). A successful read through the
reader starts with one line, so the model and the person both know where the text came from:

`[Read through the page reader (Exa), because example.org refuses automated readers.]`

Why one primitive and not `web_read`:
- The model already knows when to read a page. A second tool would make it learn when the first one gets refused, then
  repeat a call it already made.
- Every rule about an address lives in `web_fetch`: the key checks, the seen-address rule, the composed-address card,
  the off-host redirect rule, the shared-room limit (authority §3.4). The reader inherits them because it runs after
  them, inside the same call. A second tool would have to copy each one, and a copy can drift.
- Jobs and `job_check` already go through `web_fetch` (`FetchAsync`, `:262`). They get the reader without a switch.
- A tool that is offered "only when set up" needs an offer filter (the search slice's Task 4). A fallback needs none.

What it costs: the model can't ask for the reader when `web_fetch` succeeds with a useless page (a JavaScript-only shell).
That page is the browser's job (section 7). Section 8, question 2, asks whether to add an exact trigger for it.

### 2.2 The adapter contract (modelled on `ISearchProvider`)

In `Meshstead.Abstractions/Tools/PageReader.cs` (namespace `Meshstead.Tools`):

```csharp
public enum ReadFault { KeyRefused, Limit, Down, Unreadable, PageFailed }
public sealed record ReadAnswer(string? Text, ReadFault? Fault = null, int? SiteStatus = null);
public sealed record ReaderAccess(string? Url, string? Key);            // ToString leaves Key out
public interface IPageReader
{
    string Kind { get; }                                                 // "exa"
    Task<ReadAnswer> ReadAsync(string url, ReaderAccess access, HttpMessageInvoker http, CancellationToken ct);
}
```

- **It is given only the address**, normalized by `UrlText.Normalize`, the same string `web_fetch` compared and tried.
  It gets no `TurnContext`, no query, no room, person, org or agent id, and no locale or country.
- **It returns text only.** Markdown counts as text. No images, screenshots, HTML or summaries are asked for.
  `SiteStatus` is the status the provider says the site gave it, for the copy.
- **Size.** It asks the provider for at most 200,000 characters and reads at most **2 MB of decompressed bytes**, as
  `web_fetch` does (`MaxBytes`, `:104`). The tool's result cap and spill apply to its text as to any page.
- **Time.** The provider is told to stop after 12 s. The adapter gives up after 15 s. The direct attempt gets 25 s. The
  tool's timeout rises from 30 s to 45 s, so both fit in one call.
- **Transport.** A `ReaderTransport` like `SearchTransport`: no redirects (a key header must never follow a 3xx), no
  cookies, connect within 10 s. The address is the provider's fixed API host. No admin-set address in this slice.
- **Fault mapping, as search's:** 401 or 403 is `KeyRefused`. 402 or 429 is `Limit`. A 5xx, a 408, a connection failure
  or a timeout is `Down`. A 3xx, another 4xx, a body that isn't the expected JSON, or more than 2 MB is `Unreadable`.
  A 200 whose per-page status says the provider couldn't read the page is `PageFailed`. **No error body is read, kept,
  logged or returned.**

**The Exa adapter:** `POST https://api.exa.ai/contents`, headers `x-api-key`, `Content-Type: application/json`,
`Accept: application/json` and `User-Agent: Meshstead-page_reader/1.0`. The body is exactly
`{"urls":[<url>],"text":{"maxCharacters":200000},"livecrawlTimeout":12000}`. No `maxAgeHours` is sent, so Exa uses its
own copy of the page when it has one, and reads it live when it doesn't. The text comes from `results[0].text`, and the
outcome from `statuses[0]` (`status`, and `error.httpStatusCode` when it failed).

### 2.3 Where it lives

| Piece | Where | Like |
|---|---|---|
| `IPageReader`, `ReadAnswer`, `ReaderAccess` | Abstractions | `Search.cs` |
| `ExaReader`, `ReaderTransport` | `Tools/Reader/` | `BraveSearch`, `SearchTransport` |
| `ReaderSetting` (one per org: `Kind`, `ProtectedKey`, `KeyLast4`, `UpdatedAt`, `UpdatedBy`) | Core | `SearchSetting` |
| `ReaderKeySecret : IKnownSecrets` | Tools | `SearchKeySecret` |
| `GET` / `PUT /api/admin/reader` | Web/Admin | `AdminSearch`, `PutSearch` |
| The fallback | `WebFetchTool` | its only change of behaviour |

`ReaderSetting` joins `ToolsModuleTests.OwnDocuments`. `ReaderAccess` is not merged with `SearchAccess`: renaming one
type to share four lines would touch every search file for no behaviour.

## 3. Privacy and guard rules

### 3.1 What leaves the install

The page's **address** goes to a third party, Exa, which then reads the page from its own network (or from its own copy).
That is new: a direct `web_fetch` tells only the site. Nothing else goes with it. The admin card says so (section 5).

### 3.2 When the reader may be used (the floor)

The reader is tried only when **all** of these hold. Each is a floor with a full mutation proof (section 6).

1. **The address passed every check `web_fetch` makes before sending anything:** a full http or https address, at most
   2,048 characters, nothing that `KeyShapes.Carries` (key shapes, and every held secret, which now includes the reader's
   own key through `ReaderKeySecret`), and the seen-address rule or an approved card. "Can't check for keys" sends
   nothing anywhere, as now (`:217-221`).
2. **It has no user name or password** (`Uri.UserInfo` is empty). `web_fetch` doesn't refuse these today. The reader
   path does, because credentials in an address would go to a second party.
3. **The guard dialled the host as public.** `GuardedConnector` resolved it and found every address public
   (`UrlGuard.IsPublic`), and it was not let through only because an admin listed it in `AllowHosts`. So a LAN name, a
   private or loopback address, a name with no address (`NoAddress`), a floor refusal (`GuardFloor`) and an
   admin-allowed LAN host **never** reach a third party. The connector records that "dialled as public" on the request.
   That is its only change.
4. **The site refused, in one of these ways, on the address that was asked for or on a redirect `web_fetch` followed:**
   - status 401, 403, 429 or 451;
   - the connection was opened, then closed or reset before any answer;
   - the connection was opened, and no answer came within the direct attempt's 25 s.

   It is never used after a 404, a 5xx, content that isn't text, a redirect off an approved host, too many redirects, a
   "couldn't find the host", or a connect that failed before the connection opened.
5. **A reader is set up for the org,** and its key can be decrypted.

**What is sent:** the address that was asked for, normalized. It is never a redirect target. The provider follows the
site's redirects on its own network, which says nothing about ours.

### 3.3 What comes back

- **It is outside content,** exactly as a page is. `web_fetch` already sets `BringsOutsideContent` (`:157`), so a reply
  that read through the reader marks the chat (authority §3.4), cannot set up a job (`JobManageTool.Outside`), and asks
  before saving a skill. A reader failure carries only our own sentence, and is marked as `web_fetch`'s failures are now
  (`:250`).
- **Its addresses count as seen** (`ProvidesAddresses` stays true). The reader's text is the page's text, so its links
  are the page's links, as `web_fetch`'s `Links:` block is. The provider is the admin's chosen service, as the search
  index is for search results. The success line in 2.1 holds no `https?://`, so it adds no address.
- **Visibility** is the room's, as for any `web_fetch` result (`:228`).

### 3.4 Rooms, approvals, jobs

- **Shared rooms:** the same as private chats. The reader runs only on an address the room's own rules already let
  `web_fetch` send. In a marked shared-room chat, an address the agent wrote itself still needs "allow this reply" for
  its site (authority §3.4). The reader widens who sees an allowed address by one admin-chosen service. That is no
  wider than a search query, which is model-written and goes to the search service with no card.
- **The composed-address card** changes one sentence, with no setting lookup: "Fetching it sends the whole address to
  that site (and to the page reader, if one is set up and the site refuses):".
- **Always allow and yolo:** unchanged. They decide whether `web_fetch` may send the address. The reader adds no key
  for them to cover.
- **Jobs:** a job's turn and `job_check` (`FetchAsync`) use the reader with no card and no switch. "Every morning, read
  this news page" works. Each run costs one page with the provider.
- **The sandbox:** gets neither the reader nor its key. `terminal` cannot use the reader.

### 3.5 Admin, key, audit and logs

- The reader is turned on and off, and its key set, **only on the Providers page** by an admin: a "Page reader" card
  under "Web search". There is never a key in chat, a tool argument or a config file.
- The key is encrypted as model and search keys are (`ISecretProtector`). It is never returned, never in a
  `ToString`, never logged. `ReaderKeySecret` makes `web_fetch` refuse an address that carries it, and scrubs it from
  call arguments.
- **No audit row**, as for model and search keys: `UpdatedAt` and `UpdatedBy` say who changed it and when.
- **Logs** hold the call id, the reader kind, the site's host, the provider's status code and the text length. They never
  hold the full address (its path and query can carry anything), the key or any body. The chat itself shows that a page
  was read through the reader (the success line).

### 3.6 Honest identity

We send `Meshstead-web_fetch/1.0` to sites and `Meshstead-page_reader/1.0` to the provider. We never set a browser user
agent and never ask a provider to look like a browser. A provider reads under its own name. Exa's live reads say
`Mozilla/5.0 (compatible; ExaUser/1.0; +https://exauser.crawler.exa.ai)`, are signed with Web Bot Auth (RFC 9421), and Exa
states they happen "Only when a user asks for a page". That is the provider's identity and its own policy. The admin card
says so plainly. This is also why Exa ranks first (section 4).

## 4. The providers compared

Read 2026-11-18 from each provider's public docs, pricing page and terms. Nothing was signed up for or called.

| | **Exa** `/contents` | **Firecrawl** `/v2/scrape` | **Tavily** `/extract` | **Brave** |
|---|---|---|---|---|
| Reads a given address | Yes, 1-100 `urls` | Yes, one `url` | Yes, 1-20 `urls` | **No.** LLM Context takes only a query `q` (its docs list no address parameter); Answers is a chat endpoint |
| One key for search and reading | Yes (Exa search) | Yes (`/search`) | Yes | Search only |
| Price, free tier | Text $1 per 1,000 pages. $10 of credit each month, reset on the 1st, no card | 1 credit per page. 1,000 credits a month free. $19 a month for 5,000 | 1 credit per 5 basic reads. 1,000 credits a month free. $0.008 a credit | |
| What is sent to them | The address | The address, plus any options (headers, actions, proxy) | The address, plus an optional query | |
| What comes back | `text`, plus a per-address status with the site's HTTP code; may come from Exa's own copy | `markdown`, `metadata.statusCode` | `raw_content`, plus `failed_results` | |
| Identity and robots | Its own named agent, `ExaUser`, signed (Web Bot Auth). Says robots.txt "may not apply" to reads a user asked for | Reads robots.txt for the `FirecrawlAgent` token when it crawls. Says not to assume that token is its user agent. Its `proxy: auto` retries with "enhanced proxies" when the basic one fails | Its search crawler "does not advertise a differentiated user agent", so that sites allowing only Google don't turn it away | |
| Terms on what is sent | Not read (section 10). ZDR is an enterprise offer | ZDR is an enterprise option | May use and retain inputs, and train models on them (terms of 4 May 2026, §6.5, §9.2) | |
| Self-host | No | Yes, `firecrawl/firecrawl`, AGPL-3.0 | No | |

**Recommendation: Exa first.**
- It is the most honest reader. It uses a named, signed agent, used only on request, and sends no browser look-alike.
- It has the cheapest free tier for this job: about 10,000 page texts a month on the free credit.
- Its per-address status carries the site's own code, so our sentences can say what happened.
- It may answer from its own copy, which is the likeliest way past a site that drops live automated readers. That is
  not verified for the two sites in section 0 (Task 7 checks it).

**Firecrawl second, not now.** Its self-hosted server keeps addresses inside the org. But it fetches from the org's own
network, so it would need the egress floors: a host that resolved public for us could resolve to the LAN for it. And
choosing its `proxy` setting is an honest-identity question of its own. **Tavily not shipped:** it trains on inputs, and
it deliberately does not identify itself. **Brave:** no reader product, so nothing to build.

## 5. Copy

Every new sentence a person or the model reads. A task may not invent another without adding it here.

| Where | Text |
|---|---|
| `web_fetch`: connected, no answer (replaces "didn't answer within 30 seconds" for this case) | {host} accepted the connection but never answered, which usually means it blocks automated readers. |
| `web_fetch`: connected, then closed | {host} closed the connection without answering, which usually means it blocks automated readers. |
| `web_fetch`: 401, 403, 429, 451 | {host} refused web_fetch (status {n}). Sites often refuse automated readers. |
| `web_fetch`: connect timed out (unchanged meaning, now its own sentence) | web_fetch couldn't reach {host}: the connection timed out. |
| Hint after any of the first three, while no reader is set up | An admin can set up a page reader on the Providers page to read pages like this one. |
| Reader success, the first line | [Read through the page reader ({service}), because {host} refuses automated readers.] |
| Reader `PageFailed` | {host} refused web_fetch, and the page reader couldn't read the page either{ (the site answered {n})}. |
| Reader `KeyRefused` | {host} refused web_fetch. The page reader refused this server's key. An admin needs to check it on the Providers page. |
| Reader `Limit` | {host} refused web_fetch, and the page reader's limit has been reached for now. Try again later. |
| Reader `Down` | {host} refused web_fetch, and the page reader didn't answer. Try again in a moment. |
| Reader `Unreadable` | {host} refused web_fetch, and the page reader sent an answer web_fetch couldn't read. |
| Reader key can't be decrypted | {host} refused web_fetch. The page reader's key can't be read. An admin needs to enter it again on the Providers page. |
| Composed-address card reason | The agent wrote this address itself; it did not come from you or from a page it read. Fetching it sends the whole address to that site (and to the page reader, if one is set up and the site refuses): |
| Card title · description | Page reader · When a site refuses web_fetch, an agent can still read the page through a reader service. Off until a service is chosen here. |
| Card notice (Exa) | When a site refuses web_fetch, the page's address is sent to Exa, which reads the page from its own servers, or from its own copy, and sends back the text. Exa reads under its own name, not as Meshstead and not as a browser. Nothing else is sent with the address. Exa's terms apply. |
| Select · options | Service · Off · Exa |
| Key field · help · placeholder | API key · From the Exa dashboard. · •••• {last4} |
| Toasts | Page reader saved. · Page reader turned off. |
| 400s | As search's: "Choose Exa or off." · "Exa needs an API key." · "A key is at least 8 characters." · "A key holds only letters, digits and symbols, with no spaces." |
| Release note | Page reader: when a site refuses web_fetch, it can read the page through Exa, with a key from Exa. Off until an admin chooses it; the admin page says the page's address is sent to Exa. |

## 6. Testing

House rules (`docs/testing.md`): specs for rules, plain facts for mechanisms, the real host and store, stand-ins only at
the edges. A new `TestReader` replaces `IReaderTransport`, as `TestSearch` does. **A test that cannot fail on the bug it is
named for is a finding, not a nit.** Few rows: one per rule, a theory only where one rule has several examples.

**Floors (full proof; a T3 reviewer re-runs each mutation):**

| Spec or fact | Its mutation |
|---|---|
| `an_address_the_guard_refused_never_reaches_the_reader` (theory: private address, loopback, LAN name, no address, floor, admin-allowed LAN host) | Fall back on any failure |
| `an_address_carrying_a_key_or_a_held_secret_never_reaches_the_reader` (the reader's own key among them) | Skip `Carries` on the reader path; don't register `ReaderKeySecret` |
| `an_address_with_a_name_and_password_never_reaches_the_reader` | Drop the `UserInfo` check |
| `a_composed_address_reaches_the_reader_only_after_its_card_is_approved` | Run the reader before the approval need |
| `the_reader_is_sent_exactly_the_address_key_and_fixed_fields` (Core, exact request; nothing about who asked) | Add a header, or send the redirect target |
| `a_page_read_through_the_reader_is_outside_content` (the reply then cannot set up a job) | Return the reader's text without the tool's mark |
| `the_reader_key_is_never_returned_stored_in_the_clear_or_logged` (GET, raw row, `CapturedLogs` across a PUT, a read and a failure) | Return `ProtectedKey`; log the key |
| `a_providers_error_body_is_never_in_the_answer_or_the_log` | Quote the body |

**Plain code (sampled proofs):**
- `[Theory] each_refusal_kind_falls_back_and_each_other_failure_does_not`. Its rows are 401, 403, 429, 451, closed,
  silent, 404, 500, not text, couldn't find the host. Mutation: add 404 to the trigger, and its row goes red.
- `[Theory] each_reader_fault_reaches_the_model_as_its_sentence`.
- `a_silent_site_gets_the_blocks_automated_readers_sentence`, and its control `a_connect_timeout_gets_the_couldnt_reach_sentence`
  (`TestClock`).
- `with_no_reader_set_a_refusal_carries_the_hint_and_sends_nothing_else`.
- `a_job_check_reads_a_refusing_page_through_the_reader`.
- Admin routes: as search's Task 2 rows, adapted (about six), plus the route tables and `NotBodyTests`.
- `ReaderTransport`'s handler follows no redirect and keeps no cookie (one fact).

Not written: a wrapper test for generic prompt code, a row per Copy sentence beyond the fault theory, or any test against a
real provider.

## 7. Hermes parity, and the workspace browser

**Hermes.** Hermes reads pages through provider plugins (Firecrawl, Tavily, Exa, Parallel, Perplexity) that fetch and
extract on the provider's side. Meshstead keeps the direct, honest fetch first and uses a provider only for a refusal, so
an address goes to a third party only when it has to. Parity for "read this news page": yes, once a reader is set up.

**`agent-browser`, compared as a third kind of reader.** Read from `github.com/vercel-labs/agent-browser` (Apache-2.0,
v0.43.0 of 12 Nov 2026) and `agent-browser.dev`.
- **What it is:** a native Rust CLI. A background daemon drives Chrome for Testing over the DevTools Protocol, one
  command at a time (`open`, `snapshot`, `click`, `fill`, `read`, `screenshot`, ...).
- **What it reads:** `snapshot` gives the page as an accessibility tree with refs (`@e1`) to act on. `read` fetches an
  address *without* Chrome, as markdown or text. With no address, `read` reads the open tab's rendered DOM.
- **How it runs:** headless by default. Headed mode starts Xvfb by itself on a Linux host with no display. It honours
  `HTTP_PROXY`/`HTTPS_PROXY`, which is how a workspace reaches the egress forwarder. It has `--user-agent`,
  `--allowed-domains`, `--max-output` and `--content-boundaries` ("Wrap page output in boundary markers for LLM safety").
  A "stealth" plugin exists.

| | Provider reader (this design) | Workspace browser (`agent-browser`) |
|---|---|---|
| Where the page is fetched | The provider's network | The person's own workspace, through the egress guard and its floors |
| Who learns the address | The site and the provider | The site only |
| Rooms | Every room, and jobs | Milestone 1: a person's own workspace from their private chat. Shared rooms and a job's scratch have no network |
| JavaScript, clicks, app testing | No | Yes. This is what it is for |
| Identity | The provider's own named agent | A browser's own. Headless Chrome's user agent is believed to say `HeadlessChrome` (not verified) |
| Gets past a site that drops automated readers | Likely, through the provider's copy (not verified) | Unknown. It leaves from the same install address. The CDN in section 0 may fingerprint headless Chrome |
| Cost | One page of provider credit | About Chrome's size in the image and its memory, per workspace |

**Is a browser's own user agent impersonation?** No. A real browser saying it is that browser is what a browser is. It
becomes impersonation when we set `--user-agent`, install the stealth plugin, or hide the automation. Meshstead's image
and shipped skill do neither. Inside a person's own workspace with sudo, the agent could. The product doesn't do it,
teach it or ship it, and it doesn't police the owner's own machine.

**Why it is not a reader kind behind `web_fetch`:**
- It exists only in a person's own networked workspace. A fallback that works in some rooms and not others, and not in
  jobs, is a special case.
- It would make the core's `web_fetch` depend on the sandbox.
- Its real value (clicking, filling, testing an app) is not reading.

So it is **two paths**: `web_fetch` in the core, and the browser through `terminal` with the CLI in the image. A thin
Meshstead `browser` tool is not needed for rung 1.

**The marking question, which rung 1 must settle first.** Under milestone 1's Cut 4 (`2026-11-19-one-workspace.md`,
E1-7), a command does not set `FromOutside`. So a page the browser read inside a command does not mark the chat.
Reading the web inside a command is exactly the prompt-injection path the mark exists for, and a browser makes it routine.
**Before `agent-browser` goes into the image, the mark returns for commands, by one rule:** a command whose network window
made at least one connection marks its result as outside content. This is decided by the window's own count, not by the
command's name, so `curl`, `git clone` and `agent-browser` are all covered, and nothing has to parse a shell line. A
dedicated tool is not the answer: the agent could still call the CLI from `terminal`. The cost in a private chat: a reply
that ran a networked command (`npm install` included) can't set up a job, and asks before saving a skill. That is the same
cost a reply that fetched a page already pays. Section 8, question 4, asks the owner to confirm.

**What carries over to the browser:** the address floors (in the egress gate, the same floors as `GuardedConnector`), the
outside-content mark (by the rule above), the honest-identity rule, and plain failure sentences. **What doesn't:**
`IPageReader`, the fallback trigger, the reader's key and card. The browser needs no provider and no key; the workspace
network switch already exists (E1-8).

## 8. Open questions for the owner

1. **The first reader: Exa?** Default: **Exa.** The alternatives are Firecrawl (self-hostable, but needs egress work and
   its own proxy ruling) and Tavily (not recommended: it trains on inputs and doesn't identify itself).
2. **Also use the reader when `web_fetch` read a page with no text** (exactly `(The page has no text.)`)? Default:
   **no.** JavaScript-only pages are the browser's. This is one more exact trigger if wanted, never a guess.
3. **The reader in shared rooms and jobs, as in private chats?** Default: **yes**, as search. It runs only on addresses
   the room's rules already let `web_fetch` send.
4. **Commands that made a connection mark the chat again, before `agent-browser` goes into the image?** Default:
   **yes**, by the network window's count. It costs a job refusal and a skill card after a networked command in a private
   chat.

## 9. Slices, models and estimate

Order: {1, 2, 3} → 4 → {5, 6} → 7 (optional). Each task is one PR to `dev` from a fresh worktree, ships alone and leaves
the app working. Tests come first, with named mutation proofs. Every task gets an Opus review. Tasks 2, 3 and 4 also get a
T3 deep review that re-runs their full proofs.

| Task | What | Model | Size |
|---|---|---|---|
| 1 | `web_fetch`'s clearer sentences: connected but silent, closed, refused, connect timeout (the connector marks "connection opened" on the request). Useful today, with no reader | Sonnet | S |
| 2 | `IPageReader`, `ExaReader`, `ReaderTransport` and the fault mapping. Exact-request and no-error-body proofs | Opus | S |
| 3 | `ReaderSetting`, `ReaderKeySecret`, `GET`/`PUT /api/admin/reader`. A mirror of search Task 2 | Sonnet | S |
| 4 | The fallback in `WebFetchTool` (both `InvokeAsync` and `FetchAsync`): the trigger set, "dialled as public", the `UserInfo` check, the success line, timeouts 25/15/45 s, logs, the hint, the card sentence. Holds every floor in 3.2 | Opus | M |
| 5 | The Page reader card on the Providers page | Pi | S |
| 6 | Docs: release note; an exit-checklist line ("Read Exa's terms on what it keeps of the addresses sent to it, or keep the reader off by default in the release notes"); a one-line amendment in the parity roadmap | Pi | XS |
| 7 | One live probe, run by the coordinator with the owner's key in a file: one page from each site in section 0 through Exa. Record the outcome, never the text | Opus | XS |

**Estimate:** about two working days of agent time, with Task 4 the only medium one. That is about 6 new production files
and about 25 test rows. No new NuGet or npm package, and one new table (`mt_doc_readersetting`).

## 10. What was not verified

- **Exa's terms** on keeping or training on the addresses sent to it. The terms page was not read. ZDR is an enterprise
  offer, from Exa's blog and docs.
- **Whether Exa reads the two sites in section 0.** Its copy, its signed agent and its status codes are from its docs
  only. Task 7 checks.
- **Exa's exact status codes** for a bad key and for an exhausted credit. The mapping assumes search's.
- **Firecrawl's user agent on a single scrape,** and whether `/scrape` (not just a crawl) reads robots.txt.
- **Tavily Extract's user agent.** Its docs speak only for its search crawler.
- **`agent-browser`:** Chrome for Testing's size and memory in our image; whether its headless user agent says
  `HeadlessChrome`; the user agent its Chrome-less `read` sends; whether the CDN in section 0 lets headless Chrome
  through; and whether Chrome honours the proxy variables in our workspace without its own `--proxy`. Its README and
  configuration page say it honours them.
- **Hermes's plugin set** is from the owner's description. Its source was not on this machine.
- **Hindsight** was not searched: its tools weren't available to this session.

## 11. What to delete, or not build

- **Not built:** a `web_read` tool; a `reader` parameter on `web_fetch`; a "reader kinds" abstraction joining providers
  and the browser; an offer filter; provider capability flags; several readers at once, or a chain between them; a
  cache of read pages; a per-room or per-circle reader; an audit row per read; a new approval kind or standing key; a
  platform-prompt line; any browser-like user agent or stealth option; a Brave reader (Brave has none); an Exa search
  adapter (later, if wanted; it could share the key).
- **Not merged:** `ReaderAccess` with `SearchAccess`, and `ReaderKeySecret` with `SearchKeySecret`. Each is a few
  honest lines, and merging them would rename shipped search code.
- **Deleted by this design:** the ambiguous "didn't answer within 30 seconds" for a site that accepted the connection
  (Task 1), and, in the browser rung, Cut 4's "commands never mark" (section 7, after question 4).
- **Concept count:** one new concept, a page reader. It has one setting, one card and one trigger rule. The model sees
  nothing new.
