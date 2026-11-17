# Web Search, a Standalone Slice: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 1, on `origin/dev` **24c3b75**.

**Goal:** An agent can search the web. The owner said: "Every chat bot on the planet can go search for things online." An
admin chooses a search service once for the org on the Providers page: Brave's Search API with a key, or a SearXNG server
of the org's own. From then on, any agent with `web_search` ticked can search. That includes a scheduled job's turn, with
no special switch, so "every morning, search for Black Friday deals on graphics cards" works. A search needs no approval
card. The addresses in its results count as seen, so `web_fetch` opens them without a card, as it does a link on a page it
read. Search results are outside content, so a reply that searched is held to every rule that already applies to a reply
that read a web page.

**Not in this slice:** the MCP client. `web_search` was bundled with the MCP client in M1c-2 only because the keyless
default chosen then (Parallel's free tier) is served over MCP (`2026-11-11-m1c-1-sandbox-and-workspaces.md:23`). This plan
drops that default (see "The provider decision"). The two services it ships answer plain HTTP GETs, so `web_search` needs
no MCP at all.

**Evidence** (read 2026-11-17, on `origin/dev` 24c3b75 unless a web address is given):
- **The tool contract** is `Abstractions/Tools/ToolContracts.cs`. `ToolDefinition` has `ProvidesAddresses` and
  `BringsOutsideContent` (`:19-20`), and its doc says a tool that sets the first sets the second (`:15-16`). `ApprovalNeed.Fails`
  (`:124`) declines a call before any card.
- **`web_fetch`** is `Tools/BuiltIn/WebFetchTool.cs`:
  - Both flags are set (`:154-156`).
  - Key check: `KeyNeedAsync` (`:210-223`), and the "can't check, so don't send" rule (`:217-221`).
  - Its user agent is `Meshstead-web_fetch/1.0` (`:299`).
  - It never quotes a site's body. Errors name the host only (`:449-467`).
  - It goes out through `GuardedConnector`, which refuses LAN addresses (`WebFetchTransport`, `:34-56`).
- **Seen addresses:** `Agent/Turns/UrlProvenance.cs:34-55`. A result counts as a source only when the call is finished,
  succeeded, is not withheld, and its tool's definition has `ProvidesAddresses`. Addresses are compared after
  `UrlText.Normalize`.
- **Outside content:** `Agent/Turns/ToolSends.cs:47-57` marks a reply that read a result of any tool with
  `BringsOutsideContent`. `JobManageTool.cs:34,188` then refuses to create or change a job ("This reply read content from
  outside…"). `SkillManageTool.cs:19-40` puts a skill save on a card.
- **Held secrets are scrubbed** from every call's arguments before the call is stored or sent. A tool only ever sees a
  marker in their place (`tests/Meshstead.Web.Tests/Api/CallArgumentKeyTests.cs:56-74`, `DecideNextHandler.cs:642`).
  So any `IKnownSecrets` source protects every tool's arguments.
- **What a turn is offered:** `DecideNextHandler.cs:120-127`. This is the ticked tools, plus `AlwaysOffered`, filtered by
  `JobTools.OfferedTo` (`Core/Jobs/JobTools.cs:55-60`). A job's turn loses only `job_manage` and `skill_manage`
  (`NotForJobs`, `:47`).
  - The registry is fixed at startup (`Tools/ToolRegistry.cs:30-50`).
  - Tools that depend on configuration exist only when it is set (`ToolsServices.cs:68-91`, the sandbox).
  - There is no runtime switch for a tool today.
- **`TurnLoader.LoadAsync`** already loads the `Organization` once per step (`Agent/Turns/TurnLoader.cs:81`).
- **Stored keys:**
  - `StoredProvider.ProtectedKey` and `KeyLast4` (`Agent/Providers/StoredProvider.cs`).
  - `ISecretProtector` lives in `Meshstead.Agent` (`Agent/Providers/ISecretProtector.cs`). `Meshstead.Tools` cannot
    reference it: the module rule (`m1c-1` plan, Global Constraints) says Agent and Tools never reference each other.
  - Data Protection purpose `Meshstead.ProviderKeys.v1` (`Web/Admin/DataProtectionSecretProtector.cs:12`).
  - The PUT shape (`Web/Admin/PutProvider.cs`): an empty key keeps the old one, and the key is at least
    `ProviderErrors.MinScrubbedLength` (8) characters.
- **Org settings** are `Organization` switches with an `OrgAudit` row (`Web/Admin/PutJobsPaused.cs`,
  `Core/Orgs/OrgAudit.cs:4`). The kinds today are `JobsPaused`, `JobsResumed` and `JobPaused`.
- **Step timeouts:** `Program.cs:280` already gives `ExecuteTool` handlers `TurnSettings.ToolExecutionLimit`. An ordinary
  tool is one whose timeout is 60 s or less (`ToolLimits.Ordinary`).
- **The prompt** wraps every tool result in `<tool_output untrusted="true">` and neutralises a closing tag
  (`Agent/Turns/PromptBuilder.cs:524,555`). The platform prompt has no line about any single built-in tool
  (`PlatformPrompt.cs:50-61`).
- **The authority design** is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md`:
  - §3.4 has two layers.
  - Its last line: "Addresses a person typed, or that appeared on a fetched page, are not written by the agent and are
    not subject to this limit."
  - The shared-room limit on stored yeses is slice 2 and not built yet.
- **The sandbox has no network** (authority §3.4 table, `Meshstead.Sandbox/SealFlags.cs:100`). Egress is designed
  (`2026-11-16-sandbox-egress-design.md`) and not built.
- **Test helpers that exist:**
  - `FakeChatClient.OfferedTools` (`tests/Meshstead.Web.Tests/FakeChatClient.cs:64`).
  - `TestTools.FakeSearchTool` (`TestTools.cs:287`).
  - `TestWebFetch` replaces `IWebFetchTransport` (`MeshsteadFixture.cs:142`).
- **Hindsight** was not searched: its tools were not available in the session that wrote this plan.

**Architecture:**
- **`Meshstead.Abstractions`** gains:
  - `ISearchProvider`: one adapter per service. It takes the query, a count and where to send them. It never takes a
    `TurnContext`, so it cannot send anything about a person.
  - `ISecretProtector`, moved here from `Meshstead.Agent` with its namespace unchanged. The M1c-2 outline already planned
    this move (`m1c-1` plan:1306).
- **`Meshstead.Core`** gains `SearchSetting`: one document per org, id = the org's id. It holds which service is used,
  the SearXNG address, and the Brave key, encrypted as model keys are.
- **`Meshstead.Tools`** gains:
  - The two adapters (`BraveSearch`, `SearxngSearch`).
  - A transport seam (`ISearchTransport`, as `IWebFetchTransport`).
  - `SearchKeySecret`, an `IKnownSecrets`. With it, the agent scrubs the search key from every call's arguments and
    `web_fetch` refuses an address that carries it.
  - The tool, `WebSearchTool`.
- **The tool is always registered**, so an admin can tick it on any agent. `TurnLoader` reads whether the org has a
  setting, and `DecideNextHandler` leaves `web_search` out of the offer when it has none. This mirrors how `JobTools.OfferedTo`
  leaves tools out by name. The agent page says how to turn it on.
- **The admin setting** is two routes: `GET` and `PUT /api/admin/search`. It is shown as one card, "Web search", on the
  Providers page beside the model keys.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres;
Vue 3 + Vitest, shadcn-vue components in `web/src/shared/ui`. **No new NuGet or npm package.**

---

## The provider decision

**Read, with dates.** Every page was read on 2026-11-17. No key was created, printed or used.

| Service | What was read | Key / cost to the owner | Terms that matter here | Privacy (the query leaves the install) | Setup |
|---|---|---|---|---|---|
| **Parallel, free Search MCP** | `docs.parallel.ai/integrations/mcp/search-mcp` (no date shown); `parallel.ai/pricing` | No key. "Variable limits, enough for personal use." | The docs page says the Search MCP is "great for exploration and light use", and that production use or higher limits means creating an account. Pricing calls it suited to "personal and hobbyist use". The page heads it "legacy standalone server". | The page states no retention period. | Needs an MCP Streamable HTTP client. The `web_search` tool takes `objective` and `search_queries`. The result shape is not documented. |
| **Parallel, Search API** | `docs.parallel.ai/search/search-quickstart`; `…/getting-started/rate-limits`; `parallel.ai/customer-terms.md` (no date on the page) | Key in `x-api-key`. "$5 free monthly with a card on file" plus a signup credit; "Up to 5,000 free requests per month"; then from $1 per 1,000 requests; 600 requests/min. | Integration into an app for end users is allowed (§2(b)). But Customer Output "shall not be copied, cached, stored, or made available to other End Customers" (§2(b)). | "Parallel may use Customer IP to train and improve the machine learning" (§4(b)). | `POST /v1/search` with `objective`, `search_queries` and `advanced_settings.max_results`. Returns `results[]{url,title,publish_date,excerpts[]}`. |
| **Brave Search API** | `brave.com/search/api/`; `api-dashboard.search.brave.com/app/documentation/web-search/get-started`; `…/terms-of-service` ("Last updated: 1 Sep, 2026"); the API privacy notice (via search; it reported 25 Aug 2025) | Key in `X-Subscription-Token`. "$5 in free credits every month", then $5 per 1,000 requests; a card is asked for "to prevent abuse". The page's own header says "Up to $20", so the page conflicts with itself. | Storing or caching results is prohibited except "transient storage needed to run your Customer Applications" (§3(b)(i)). No training on results (§3(b)(xiii)). Attribution optional. | Query logs kept 90 days "for billing and troubleshooting". Brave says it collects no identifier linking a query to a person. Zero retention is an enterprise option. | `GET /res/v1/web/search?q=&count=` (count max 20). Returns `web.results[]{title,url,description}`. |
| **Tavily** | `docs.tavily.com/documentation/api-credits`; `tavily.com/terms` ("Last updated: May 4, 2026") | Key. "1,000 free API Credits every month. No credit card required." 1 credit per basic search, then $0.008 per credit. | No explicit limit on storing Output. | Tavily and its AI providers may "use, process, analyze, and retain Customer Input" for training (§6.5). Some third-party providers "may not be required to maintain the confidentiality" of it (§6.7). | REST. |
| **Serper** | `serper.dev` | "2,500 free queries", no card; price not shown on the part read. | Sells Google results ("Google Search API", "SERP API"). Google's `robots.txt` disallows `/search` for every agent (read 2026-11-17). | Not read. | REST. |
| **Google Programmable Search JSON API** | Search results quoting Google's notice (third-party, not Google's own page) | Closed to new customers. Shuts down 1 January 2027. | | | Not an option. |
| **SearXNG, self-hosted** | `docs.searxng.org/dev/search_api.html` | No key and no fee. The owner runs one more container. | No third-party terms at the Meshstead level. The engines it queries have their own terms, and those are the operator's to weigh. | The query goes to the operator's own server, which forwards it to the engines it is set to use, from its own address. | `GET /search?q=&format=json`. JSON must be enabled under `search.formats` in `settings.yml`, or the answer is 403 ("many public instances have these formats disabled"). The JSON field names are not on that page (see "What was not verified"). |

**What it means for the four criteria:**

1. **Cost to the owner.** Every hosted service with terms that fit a production product needs an account and a key. The
   free monthly allowance covers a small org's chats plus a morning job:
   - Brave: about 1,000 searches.
   - Parallel: about 5,000.
   - Tavily: 1,000, with no card.
   - SearXNG costs nothing beyond the container.
2. **Setup friction ("self-host ease").** The one keyless hosted option is Parallel's free MCP endpoint, and its own docs
   scope it to light, personal use and send production users to an account. So no install can ship searching with no
   step. The smallest step is one key, pasted once, on the page that already holds model keys. SearXNG needs no account
   and no key, but it is one more container, which the installer must not require by default.
3. **Terms.**
   - Brave and Parallel both restrict storing results.
   - Meshstead keeps every tool result in the chat's history, as every agent product does. Whether a chat history is
     "transient storage needed to run" the app (Brave) is not settled by the text.
   - Parallel's wording ("shall not be … stored, or made available to other End Customers") reads stricter, and a shared
     room shows a result to several people.
   - Tavily has no storage limit, but takes a perpetual license to queries and trains on them.
   - In every case the account, and so the terms, belong to the org that runs the install, not to Meshstead.
4. **Privacy.** The words of each search leave the install. Brave says it receives no identifier that links a query to
   a person, keeps logs 90 days, and does not train on queries. Parallel and Tavily say they may train on them.
5. **Result quality.** Not measured here (see "What was not verified"). Brave and Parallel run their own indexes, and
   Parallel's results are tuned for agents. Brave's snippets are short. Snippets are all this tool returns.

**Decided (default; the owner can override):**
- **Brave's Search API is the first service on the page; SearXNG is the one alternative.** No third adapter.
  - Brave is the hosted service with the best privacy terms. Its adapter is the smallest: one GET, one header.
  - SearXNG keeps searches on the org's own server, with no third-party terms and no key.
- **Search is off until an admin chooses a service.** A search sends text to a third party, so it is turned on knowingly,
  on a card that says so (Copy), as a model provider is added knowingly. It is not on by default.
- **Parallel is not shipped in this slice.**
  - The keyless MCP endpoint's terms are for light, personal use. They do not fit a public product's default, so the
    reason M1c-2 bundled search with the MCP client is gone.
  - Parallel's keyed REST API would be a one-file third adapter behind the same interface. It is the drop-in if the
    owner values its larger free allowance over its training clause.
- **A minimal hand-written MCP call** would answer the MCP question, though it is not built. Only the keyless Parallel
  endpoint needs MCP. One `tools/call` over Streamable HTTP means four steps:
  1. POST `initialize`.
  2. Keep the `Mcp-Session-Id` header.
  3. POST `notifications/initialized`.
  4. POST `tools/call`, then read either a JSON body or `text/event-stream` `data:` lines.
  That is about 150 lines and a parser, which is much smaller than the MCP client with the SDK. It is still not
  recommended, because the endpoint's own terms scope it to light personal use and its result shape is undocumented.

---

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged.
  - Branch `feat/web-search-<n>`; the PR goes to `dev`.
  - Never stack branches, never push `dev`/`main`, never merge.
  - **Order** (the edges are shared files, named in each task):
    - **{1, 2} → 3 → {4, 5} → 6.**
    - Tasks 1 and 2 share no file.
    - Task 3 needs Task 1's contract and Task 2's setting and secret.
    - Tasks 4 and 5 share no file: 4 is the turn path and its tests, 5 is the admin tool listing and the web app.
    - Task 6 (docs) lands last, so the release note describes what merged.
    - Task 7, the live probe, is optional and after deploy.
  - Every task ships alone, and leaves the app working:
    - Before Task 3 there is no tool.
    - Before Task 4 the tool is offered whenever it is ticked, and answers "not set up" plainly.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each
    break, its red test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.**
  - Rows marked **(full proof)** guard a secret, another person's privacy or the address rule, and get a full proof that
    a reviewer re-runs. The rest get sampled proofs.
- **Commands** (foreground only; never start a second copy of a run that is still going; check `ps` first).
  `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`, then the full Web suite before every commit.
  - Web app: `cd <wt>/web && pnpm test && pnpm typecheck` (Task 5).
  - **Codegen** after Tasks 2 and 3, on a scratch copy so the worktree never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0, and both exit codes go in the PR.
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>`.
  - One endpoint per file (`LayoutTests`), each with `[NotBody] Person caller`.
  - Refusals are `Refusals` `ProblemDetails` from `LoadAsync` or `Validate`.
  - A success is the resource, or `[EmptyResponse]` with side effects returned (`IStorageAction<T>`). No `IResult`.
- **Secrets are never returned or logged.** This covers the search key in a response body, a ProblemDetails, a log line,
  a tool result, an event, a trace tag and a `ToString`. `SearchSetting` and `SearchAccess` override `ToString` to leave
  the key out, as `PutProvider` does (`PutProvider.cs:18`). A provider's error body is never quoted to the model or
  logged, because a service can echo the key or the query.
- **No person's identity leaves the install.** This means no name, person, room, thread, org or agent id, no session id,
  no locale or country derived from a person, and no forwarding header. The adapter signature makes this structural: it
  takes no `TurnContext`.
- **Stored shapes only grow.** There is one new document (`SearchSetting`) and one `OrgAuditKind` member, appended.
  No personal names in code, tests or comments. Tests use the existing fixtures (`FamilyAsync`) and add no names.
- **Product copy:**
  - Neutral words (org, room, person, team, admin, owner), never "household", and no first person.
  - Every new sentence a person or the model reads is in "Copy" below. A task may not invent another without adding it
    there.
- **Review:**
  - Every task gets an Opus review with an **Idiom verdict** in the PR template.
  - Tasks 2, 3 and 4 also get a T3 deep review that re-runs every **(full proof)** mutation: they touch a secret, the
    address rule and what leaves the install.
  - Green CI is not review.

**Shared files** (merge in task order):
- `src/Meshstead.Tools/ToolsServices.cs`: Task 2 registers `SearchKeySecret`. Task 3 registers the adapters, the
  transport and the tool.
- `src/Meshstead.Web/Program.cs`: Task 2 adds `opts.Schema.For<SearchSetting>()` beside the other documents.
- `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs`, `Architecture/EndpointAuthorizationTests.cs` (`Audiences`) and
  `Architecture/CallerMiddlewareTests.cs` (`Converted`): Task 2 adds `GET` and `PUT /api/admin/search`, each
  `Audience.AdminPolicy`. The pinned route count grows by 2 from its value at Task 2's base.
- `tests/Meshstead.Web.Tests/Api/ToolRegistrationTests.cs`: Task 3 adds `web_search`.
- `tests/Meshstead.Web.Tests/MeshsteadFixture.cs`: Task 3 swaps in `TestSearch` for `ISearchTransport`, as it does
  `TestWebFetch` (`:142`).

## Binding points (each binds every task it names)

- **Tasks 1, 3, the address rule.** Every address in a result is `UrlText.Normalize`d before it is written, so
  `UrlProvenance` extracts the same string `web_fetch` compares. A hit is left out when:
  - its address does not normalize (not http or https, or over 2,048 characters);
  - any `KeyShapes.Forms` of it `LooksLikeAKey` (as `HtmlText.Links` step 4 does);
  - **it repeats the query**: when the trimmed query is 8 characters or more, any form of the address contains it,
    ignoring case.
  The last rule is what keeps the search from being a laundry. Without it, the model could search for an address it
  composed and get it back as "seen" from a service that builds result addresses out of the query. Some SearXNG engines
  do that.
- **Task 3, the query is never in the result.** Not as a heading, an echo or "Results for …". The result is only what the
  service returned, so a composed address placed in a query can never come back as seen.
- **Task 3, read-only.**
  - `Effect = ToolEffect.Read`.
  - `ApprovalNeededAsync` returns null, or `ApprovalNeed.Fails`. It never returns a need a person answers.
  - `ProvidesAddresses: true, BringsOutsideContent: true`.
  - Result visibility is the room's, as `web_fetch`'s is.
- **Task 3, what is sent.** The adapters send only what is listed in Task 1's request rows: the query, the count, and the
  key header (Brave) or nothing else (SearXNG), plus `User-Agent: Meshstead-web_search/1.0` and `Accept: application/json`.
- **Tasks 2, 3, where it goes.** The search transport is **not** `web_fetch`'s guarded transport. The service's address is
  the admin's choice and may be on the LAN, as a model provider's address may (`ProviderRules.ValidBaseUrl`). The
  transport does the following:
  - follows no redirects;
  - keeps no cookies;
  - reads at most 1 MB of an answer;
  - connects within 10 s, and gives up on an answer after 15 s.
- **Tasks 2, 4, off means not offered.** With no `SearchSetting` for the org, `web_search` is in no turn's offer, whether
  or not it is ticked. Once there is one, it is offered at the next step. If a call arrives after search was turned off,
  it fails with the "not set up" sentence and sends nothing.
- **Task 4, jobs.** A job's turn is offered `web_search` as any turn is: `JobTools.OfferedTo` does not change. A turn that
  searched has read outside content: `job_manage` refuses to create or change a job in that reply, and a skill save asks
  on a card. A job's own turn is never offered either tool anyway.
- **All tasks, the sandbox.** Nothing in this slice gives the sandbox network, and the search key never goes to it. In a
  workspace, `terminal` cannot search.

## Shared rooms and the authority design

In a shared room, a search's result addresses count as seen, as a fetched page's links already do. This is acceptable
because of authority §3.4:
- **The limit there is on addresses the agent wrote itself.** §3.4 ends: "Addresses a person typed, or that appeared on a
  fetched page, are not written by the agent and are not subject to this limit."
- **The service's index chose the result addresses, not the model.** The address rule above is what makes that true for
  a search, too: no result repeats the query, and no result carries a key shape. Held keys never reach the query, because
  the agent scrubs them first.
- **Hostile content can still steer a search** (for example "search site:attacker.example"). The address then fetched is
  one the index already held, so it carries no room data. This is the same exposure as following a link on a hostile page,
  which §3.4 already accepts.
- **The query is not an exit to an attacker.** It goes to the one service the admin chose, as the conversation already
  goes to the model provider the admin chose. Neither is an address a hostile page can pick. The admin card says the words
  of each search are sent to that service.
- **`web_search` sets `BringsOutsideContent`,** so it marks a chat as having read outside content (§3.4 "What marks a
  chat"). When slice 2 moves the shared-room limit into the one place a stored yes is decided, a chat that searched is
  covered with no change here.

---

### Task 1 [Sonnet]: The search contract and two adapters

Why first: it is pure code with no wiring, so it can run beside Task 2. Shippable alone: nothing calls it yet.

**Files:**
- Create: `src/Meshstead.Abstractions/Tools/Search.cs` (namespace `Meshstead.Tools`).
- Create: `src/Meshstead.Tools/Search/BraveSearch.cs`, `SearxngSearch.cs`, `SearchHits.cs`.
- Test: Core `SearchAdapterTests.cs`, `SearchHitsTests.cs` (new).

**Interfaces:**
- `sealed record SearchHit(string Title, string Url, string Snippet)`.
- `enum SearchFault { KeyRefused, Limit, Down, Unreadable, FormatOff }`.
- `sealed record SearchAnswer(IReadOnlyList<SearchHit> Hits, SearchFault? Fault = null)`, with
  `static SearchAnswer Failed(SearchFault f)`.
- `sealed record SearchAccess(string? Url, string? Key)`. `ToString` leaves `Key` out.
- `interface ISearchProvider { string Kind { get; } bool NeedsKey { get; } bool NeedsUrl { get; }
  Task<SearchAnswer> SearchAsync(string query, int count, SearchAccess access, HttpMessageInvoker http, CancellationToken ct); }`.
  The interface takes no `TurnContext` (binding point).
- **`BraveSearch`** (`Kind = "brave"`, `NeedsKey`):
  - The request is `GET https://api.search.brave.com/res/v1/web/search?q=<query>&count=<count>`, with the headers
    `X-Subscription-Token: <key>`, `Accept: application/json` and `User-Agent: Meshstead-web_search/1.0`. Nothing else is
    sent: no country, language, safesearch or session.
  - Hits are read from `web.results[]`: `title`, `url` and `description`. A missing `web` means no hits.
- **`SearxngSearch`** (`Kind = "searxng"`, `NeedsUrl`):
  - The request is `GET <url>/search?q=<query>&format=json`, keeping a path prefix in `<url>`. The headers are
    `Accept: application/json` and the user agent. No key.
  - Hits are read from `results[]`: `title`, `url` and `content`.
- **Status mapping, both adapters:**

  | Status | Fault |
  |---|---|
  | 401, or 403 from Brave | `KeyRefused` |
  | 403 from SearXNG | `FormatOff` |
  | 402, 429 | `Limit` |
  | 5xx, 408, a connection failure, a timeout | `Down` |
  | Non-JSON, or JSON of the wrong shape | `Unreadable` |
  | Any other 4xx | `Unreadable` |

  An answer over 1 MB is `Unreadable`. Neither adapter reads, keeps or returns an error body.
- **`static IReadOnlyList<SearchHit> SearchHits.Shape(IEnumerable<SearchHit> raw, string query, int count)`:**
  1. Reduce `Title` and `Snippet` with `HtmlText.From`, put them on one line, and cut them to 200 and 400 characters.
  2. Normalize `Url` with `UrlText.Normalize`.
  3. Apply the address rule (binding point).
  4. Drop duplicate addresses, keeping the first (ordinal).
  5. Keep at most `count`.
  An empty title becomes the address's host.

- [ ] **Step 1: Failing tests** (a stub `HttpMessageHandler` records each request and serves a fixture):
  - `SearchAdapterTests`:
    - `brave_sends_exactly_the_query_count_key_accept_and_user_agent` **(full proof)**. It asserts the full URL, and that
      the header set is exactly the four named.
    - `searxng_sends_exactly_the_query_and_json_format_under_its_path_prefix` **(full proof)**. Base `http://searx.test/sx`
      gives `http://searx.test/sx/search?q=…&format=json`.
    - `brave_reads_title_address_and_description`.
    - `searxng_reads_title_address_and_content`.
    - `an_answer_with_no_results_is_an_empty_list`.
    - `[Theory] each_status_maps_to_its_fault`.
    - `searxng_403_is_format_off`.
    - `an_answer_over_a_megabyte_is_unreadable`.
    - `an_error_body_is_never_in_the_answer`. The body holds the key and the query; the answer is just the fault.
    - `a_timeout_is_down`.
  - `SearchHitsTests`:
    - `tags_and_entities_are_removed_and_fields_are_cut`.
    - `a_non_http_or_unparseable_address_is_left_out`.
    - `a_key_shaped_address_is_left_out` **(full proof)**.
    - `an_address_that_repeats_the_query_is_left_out` **(full proof)**. Query `https://composed.example/?d=abc12345`; a hit
      whose address is that address, percent-encoded or not, is dropped.
    - `an_address_that_shares_words_with_the_query_is_kept` (control). Query `black friday graphics card deals`; hit
      `https://shop.example/black-friday-graphics-card-deals` is kept.
    - `a_query_under_eight_characters_drops_nothing_by_that_rule` (control).
    - `duplicates_are_dropped_and_count_is_kept`.
- [ ] **Step 2: Run** `*SearchAdapter*`, `*SearchHits*`. They fail to compile, because the types do not exist.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same → PASS. **Mutation proofs:**
  - Add `&country=us` to Brave's query → the exact-request test goes red.
  - Drop the repeat rule → `…repeats_the_query…` goes red, and its controls stay green.
  - Drop the key-shape filter → `a_key_shaped_address…` goes red.
  - Return the error body as the fault's text → `an_error_body…` goes red.
- [ ] **Step 5: Commit** `feat(search): a search contract, with Brave and SearXNG adapters`.

**Shapes:** none (no Wolverine or Marten code).

**Delete:** nothing.

---

### Task 2 [Opus]: The org's search setting, its key, and its two admin routes

Why now: it can run beside Task 1, and Task 3 needs both. Shippable alone: an admin can store a setting, and nothing reads
it except the key's `IKnownSecrets`. That alone makes `web_fetch` refuse an address carrying the key.

**Files:**
- Move: `src/Meshstead.Agent/Providers/ISecretProtector.cs` → `src/Meshstead.Abstractions/Secrets/ISecretProtector.cs`.
  The namespace `Meshstead.Providers` is unchanged. A pure move: no other file changes except `using`s if the compiler asks.
- Create: `src/Meshstead.Core/Search/SearchSetting.cs` (namespace `Meshstead.Search`).
- Create: `src/Meshstead.Tools/Search/SearchKeySecret.cs`.
- Create: `src/Meshstead.Web/Admin/AdminSearch.cs` (GET), `PutSearch.cs` (PUT).
- Modify: `src/Meshstead.Core/Orgs/OrgAudit.cs` (append `SearchChanged`); `src/Meshstead.Tools/ToolsServices.cs`;
  `src/Meshstead.Web/Program.cs`.
- Test: Web `Api/AdminSearchTests.cs`, `Api/SearchKeySecretTests.cs` (new); the three route tables.

**Interfaces:**
- **`sealed class SearchSetting`** has `Guid Id` (the org's id), `string Kind` (`"brave"` or `"searxng"`),
  `string? Url`, `string? ProtectedKey`, `string? KeyLast4`, `DateTimeOffset UpdatedAt` and `Guid UpdatedBy`.
  - Its doc says the key is kept only encrypted by `ISecretProtector`, under the same purpose as model keys.
  - `ToString` leaves `ProtectedKey` out.
  - No setting means search is off.
- **`GET /api/admin/search`** returns `SearchView(string Kind, string? Url, bool KeySet, string? KeyLast4)`. The kind is
  `"off"` when there is no setting. It never returns the key or its encrypted form. `[Authorize(Policy = Policies.Admin)]`.
- **`PUT /api/admin/search`** takes `PutSearch(string Kind, string? Url, string? ApiKey)`, and its `ToString` leaves
  `ApiKey` out. It answers 204.
  - **Validate** returns the Copy rows:
    - The kind must be `off`, `brave` or `searxng`.
    - Brave with no key and no stored key is refused.
    - A key under 8 characters is refused (`ProviderErrors.MinScrubbedLength`).
    - A SearXNG address must be an absolute http or https URL, with no user name, password, query or fragment.
      Nothing secret may hide in a field the GET returns.
  - **Put** returns `(IStorageAction<SearchSetting>, IStorageAction<OrgAudit>)`:
    - `off` gives `Storage.Delete`. A new or changed setting gives `Storage.Store`.
    - An empty key keeps the stored one, as `PutProvider` does. Changing the kind to SearXNG clears the key.
    - One `OrgAudit` row of kind `SearchChanged` is written when anything changes, and none when nothing does.
  - **LoadAsync** loads the existing setting by `caller.OrgId` (`IQuerySession.LoadAsync`), as `PutJobsPaused` does.
- **`SearchKeySecret : IKnownSecrets`** answers with the decrypted key of every stored `SearchSetting`. A key that can't
  be decrypted is left out. It is registered in `AddMeshsteadTools`, beside `SandboxTokenSecret`.
- **`Program.cs`:** `opts.Schema.For<SearchSetting>()`.

- [ ] **Step 1: Failing tests:**
  - `AdminSearchTests`:
    - `with_nothing_set_search_is_off`.
    - `an_admin_sets_brave_and_the_answer_never_holds_the_key` **(full proof)**. The GET body is scanned for every
      8-character piece of the key and for the stored encrypted text.
    - `the_stored_key_is_encrypted` **(full proof)**. The raw `mt_doc_searchsetting` row holds no 8-character piece of
      the key.
    - `an_empty_key_keeps_the_stored_one`.
    - `switching_to_searxng_clears_the_key`.
    - `off_deletes_the_setting`.
    - `[Theory] each_bad_body_gets_its_sentence`.
    - `a_searxng_address_with_a_password_is_refused` **(full proof)**.
    - `a_change_leaves_one_audit_row_and_a_repeat_leaves_none`.
    - `a_person_who_is_not_an_admin_is_refused` (via `EndpointAuthorizationTests`).
    - `the_put_body_never_prints_its_key` (`ToString`).
    - `no_log_line_holds_the_key` **(full proof)**, with `CapturedLogs`, across a PUT, a GET and a failed PUT.
  - `SearchKeySecretTests`:
    - `web_fetch_refuses_an_address_carrying_the_search_key` **(full proof)**. The transport sees no request, and the
      answer is the fixed `CarriesAKey` text.
    - `a_call_carrying_the_search_key_is_scrubbed_before_any_tool_sees_it` **(full proof)**, shaped as
      `CallArgumentKeyTests.the_execute_tool_sent_for_a_call_carrying_a_key_holds_no_part_of_it`, with `fake_search`.
    - `an_undecryptable_key_is_left_out_and_does_not_throw`.
- [ ] **Step 2: Run** `*AdminSearch*`, `*SearchKeySecret*` and the three route tables → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**
  - Return `ProtectedKey` in the view → `…never_holds_the_key` goes red.
  - Store the key unencrypted → `…is_encrypted` goes red.
  - Don't register `SearchKeySecret` → both `SearchKeySecretTests` full rows go red.
  - Accept userinfo → `…with_a_password…` goes red.
  - Always insert the audit row → `…a_repeat_leaves_none` goes red.
  - Drop the policy → the authorization table goes red.
- [ ] **Step 5: Commit** `feat(search): the org's search setting; its key is stored encrypted and never sent back`. Deploy
  note: one new table (`mt_doc_searchsetting`).

**Shapes:**
- wolverine-http-fundamentals ("Preferred file layout"; a container-registered concrete type is a service, never the
  inferred body).
- wolverine-http-return-types (decision table: the resource for GET; "A fixed success with no body" for PUT).
- wolverine-handlers-declarative-persistence ("`IStorageAction<T>` return types": `Storage.Store`, `Storage.Delete`,
  `Storage.Nothing`; "Combining storage actions with other return types").
- wolverine-handlers-railway-programming (`Validate` returning `ProblemDetails`).

**Delete:** nothing.

---

### Task 3 [Opus]: The `web_search` tool

Why now: it needs Tasks 1 and 2. Shippable alone: while Task 4 is not merged, the tool is offered whenever it is ticked,
and with no setting it answers the "not set up" sentence.

**Files:**
- Create: `src/Meshstead.Tools/Search/WebSearchTool.cs`, `SearchTransport.cs` (`ISearchTransport` and its production
  implementation).
- Modify: `src/Meshstead.Tools/ToolsServices.cs`.
- Test: Web `Api/WebSearchTests.cs` (new); `tests/Meshstead.Web.Tests/TestSearch.cs` (new: an `ISearchTransport` whose
  invoker records each request and serves a scripted answer per host); `MeshsteadFixture.cs`; `ToolRegistrationTests.cs`.

**Interfaces:**
- **`ISearchTransport { HttpMessageInvoker Create(); }`.** The production transport is one shared invoker over a
  `SocketsHttpHandler` with:
  - `AllowAutoRedirect = false`, `UseCookies = false`, `Credentials = null`;
  - `ConnectTimeout = 10 s`, `PooledConnectionLifetime = 2 min`, `AutomaticDecompression = All`.
  The system proxy is honoured: unlike `web_fetch`, there is no guard to bypass.
- **`WebSearchTool(IEnumerable<ISearchProvider> providers, ISearchTransport transport, IEnumerable<IKnownSecrets> secrets, ISecretProtector protector)`.**
  - Name `web_search`.
  - Description: the Copy row.
  - Schema: `{"type":"object","properties":{"query":{"type":"string","description":…},"count":{"type":"integer","minimum":1,"maximum":10,"description":…}},"required":["query"]}`.
  - `ToolEffect.Read`, `TimeSpan.FromSeconds(20)`, `ProvidesAddresses: true`, `BringsOutsideContent: true`.
  - `count` defaults to 5, and is clamped to 1..10.
  - `MaxQueryChars = 400`. `MaxResultChars = 8_000`: hits are added until the next would pass this, so the result is never
    cut by the 16,000 cap and never spilled.
- **`ApprovalNeededAsync`** returns null, except it returns `ApprovalNeed.Fails` with the Copy sentence for:
  - no query, or a query that is only whitespace;
  - a query over 400 characters;
  - a query that `KeyShapes.Carries` any held secret or shape (asked of every `IKnownSecrets`);
  - held secrets that can't be listed (the "can't check" sentence, as `web_fetch`'s `:217-221`).
- **`InvokeAsync`:**
  1. Repeat the same checks.
  2. Load the org's `SearchSetting` (`IQuerySession` from `services`, keyed by the room's org). None gives "not set up".
  3. Decrypt the key. A failure gives the "key can't be read" sentence.
  4. Pick the provider by `Kind`.
  5. Call it under a 15 s token linked to `ct`. The caller's own cancel stays a cancel.
  6. `SearchHits.Shape` the hits.
  7. Return `ToolResult.Ok` with visibility `Visibility.Of(Scope.Room(ctx.Room))`.
  - **The result format**, exactly: `"1. {title}\n{url}\n{snippet}\n\n2. …"`. With no hits it is the "No results" sentence.
    **The query never appears in it** (binding point). A fault returns `ToolResult.Fail` with its Copy sentence.
  - It never throws, except on the caller's cancel.
  - Logs carry the call id, the provider kind, the hit count and the status code only. Never the query, the key or a
    body.

- [ ] **Step 1: Failing tests** in `WebSearchTests` (full turns with the fake model and `TestSearch` serving Brave's
  fixture, unless the row says otherwise):
  - `a_search_returns_titles_addresses_and_snippets_in_order`.
  - `count_is_clamped_and_defaults_to_five`.
  - `a_search_needs_no_card` **(full proof)**. Zero `ApprovalRequested` events, in a private chat and in a shared room.
  - `a_listening_turn_can_search`. An optional turn is offered only Read tools; this row is the control for `Effect`.
  - `the_query_is_never_in_the_result` **(full proof)**:
    1. The query is `see http://composed.example/x`.
    2. The model then fetches `http://composed.example/x`.
    3. That fetch asks, and the result text does not contain the query.
  - `a_key_shaped_query_is_refused_and_nothing_is_sent` **(full proof)**. Sent as an `ExecuteTool` directly, as
    `WebFetchKeyTests` does. It gets the fixed sentence, `TestSearch` saw no request, and there is no card.
  - `a_query_carrying_a_held_key_is_refused_by_the_tool_itself` **(full proof)**. Sent as an `ExecuteTool` directly, so
    it skips the agent's scrub. It uses the stored provider key from `CallArgumentKeyTests` and gets the fixed sentence,
    with no request.
  - `when_held_secrets_cannot_be_listed_nothing_is_sent` **(full proof)**.
  - `a_query_over_400_characters_is_refused`.
  - `the_request_carries_no_person_room_or_org` **(full proof)**:
    1. The search runs from the shared room.
    2. Every recorded request (URL, headers, body) is scanned.
    3. It must contain none of: the speaker's display name and id, the room, thread, turn, org and agent ids, and the
       org's name.
    4. Its header names must be exactly the adapter's set.
  - `with_no_setting_a_call_fails_plainly_and_sends_nothing`.
  - `[Theory] each_fault_reaches_the_model_as_its_sentence` (KeyRefused, Limit, Down, Unreadable, FormatOff), with no
    body text.
  - `a_slow_service_is_down_after_fifteen_seconds` (`TestClock` or a stalled handler).
  - `a_searxng_setting_searches_the_address_it_names` (a LAN address, `http://searxng:8080`: not refused).
  - `the_result_reaches_the_model_inside_the_untrusted_wrapper`. A hit title holds `</tool_output>`; the fake model's
    prompt shows it neutralised, inside `<tool_output untrusted="true">`.
  - `no_log_line_holds_the_query_or_the_key` **(full proof)**.
- [ ] **Step 2: Run** `*WebSearch*`, `*ToolRegistration*` → FAIL (no tool). **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**
  - Return an `ApprovalNeed` → `a_search_needs_no_card` goes red.
  - Set `Effect = Write` → `a_listening_turn_can_search` goes red.
  - Prefix the result with `Results for: {query}` → `the_query_is_never_in_the_result` goes red.
  - Drop the tool's `Carries` check → both key rows go red.
  - Drop the "can't check" branch → its row goes red.
  - Add an `X-Meshstead-Room` header carrying the room id → the no-identity row goes red.
  - Remove `Neutralised` around tool results in `PromptBuilder` → the wrapper row goes red.
  - Log the query → its log row goes red.
- [ ] **Step 5: Commit** `feat(search): web_search, read-only, its results a source of addresses and outside content`.

**Shapes:** none new. The tool reads its setting through the message's scope (`services`), as `ListStore` and
`ArtifactStore` are reached. A tool keeps no scoped service (`ToolsServices.cs:13`).

**Delete:** nothing.

---

### Task 4 [Opus]: Offered only when set up; what a search means for the rest of the turn

Why now: it needs Task 3. Shippable alone: it narrows the offer, and pins the address and outside-content rules for the
real tool.

**Files:**
- Modify: `src/Meshstead.Agent/Turns/TurnLoader.cs`. `LoadedTurn` gains a trailing, non-positional
  `bool SearchReady { get; init; }`, so the existing deconstruction at `DecideNextHandler.cs:112` is unchanged. It is set
  by one `LoadAsync<SearchSetting>(room.OrgId)` beside `:81`.
- Modify: `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:125`). When `!loaded.SearchReady`, `web_search` is removed
  from `agentTools`. The name is `Meshstead.Search.SearchSetting.ToolName = "web_search"`, a const in Core, because the
  agent module cannot see `WebSearchTool`.
- Test: Web `Api/WebSearchTurnTests.cs` (new).

**Interfaces:** none beyond the two lines above. `JobTools.OfferedTo`, `UrlProvenance` and `ToolSends.ReadOutside` are not
changed: the flags do the work, and these tests pin it.

- [ ] **Step 1: Failing tests** in `WebSearchTurnTests`:
  - `with_no_setting_web_search_is_not_offered_even_when_ticked` **(full proof)**. `FakeChatClient.OfferedTools` holds
    no `web_search`.
  - `once_set_up_it_is_offered_at_the_next_step` (control).
  - `a_result_address_is_fetched_without_a_card` **(full proof)**:
    1. Step 1 searches. The Brave fixture returns `http://a.example/post`.
    2. Step 2 fetches it.
    3. The fetch runs, with zero `ApprovalRequested` events.
  - `an_address_not_in_the_results_still_asks` **(full proof)**. Step 2 fetches `http://a.example/other` → the turn parks
    on the composed-address card.
  - `a_result_address_with_an_added_query_still_asks` **(full proof)** (`http://a.example/post?q=x`).
  - `in_a_shared_room_a_result_address_is_fetched_without_a_card`.
  - `a_reply_that_searched_cannot_set_up_a_job` **(full proof)**. In a private chat, a search followed by
    `job_manage create` is refused with `JobManageTool.Outside`.
  - `a_reply_that_searched_asks_before_saving_a_skill`. `skill_manage` puts it on a card.
  - `a_job_turn_is_offered_web_search_and_its_reply_posts`. A daily job whose agent has `web_search` ticked searches and
    posts to Briefs & alerts with no card. This covers "every morning, search for …".
  - `a_job_turn_still_is_not_offered_job_or_skill_management` (control on `NotForJobs`).
- [ ] **Step 2: Run** `*WebSearchTurn*` → the not-offered row FAILS. The rest may pass already on Task 3. Pin them anyway:
  each has a mutation below.
- [ ] **Step 3: Implement** the two lines.
- [ ] **Step 4: Run** the same and the full Web suite → PASS. **Mutation proofs:**
  - Drop the filter → the not-offered row goes red.
  - Set `ProvidesAddresses: false` on `web_search` → `a_result_address_is_fetched_without_a_card` goes red, and
    `…not_in_the_results…` stays green.
  - Make `UrlProvenance` treat every candidate as seen → `…not_in_the_results…` and `…added_query…` go red.
  - Set `BringsOutsideContent: false` → `a_reply_that_searched_cannot_set_up_a_job` and the skill row go red.
  - Add `web_search` to `NotForJobs` → the job row goes red.
- [ ] **Step 5: Commit** `feat(search): web_search is offered once an admin has set it up`.

**Shapes:** none (no new Wolverine shape; one more document load in the existing loader).

**Delete:** nothing.

---

### Task 5 [Sonnet; a Pi candidate]: The Web search card, and the agent page's hint

Why now: it needs Task 2's routes, and can run beside Task 4.

**Files:**
- Modify: `src/Meshstead.Web/Admin/AdminTools.cs`. `ToolListing` gains a trailing `string? Note`. `web_search` gets the
  "not set up yet" Copy row when the caller's org has no `SearchSetting`.
- Create: `web/src/features/admin/components/SearchCard.vue`.
- Modify: `web/src/features/admin/pages/ProvidersPage.vue` (the card, under the model providers);
  `web/src/features/admin/pages/AgentsPage.vue` (shows `note` under a tool's name);
  `web/src/features/admin/api.ts` (`getSearch`, `saveSearch`, `ToolListing.note`); `web/src/shared/query/keys.ts`.
- Test: Web `Api/AdminToolsTests.cs` (one row, new or added); web `SearchCard.test.ts` (new), `AgentsPage.test.ts`.

**Behaviour:**
- **The card** uses house components only: `Card`, `Field`, `Select`, `Input`, `Button`.
  - It holds one select (Off · Brave Search API · SearXNG), and shows the key field for Brave or the address field for
    SearXNG.
  - The key field is never filled from the server. Its placeholder is `•••• {last4}`, as ProvidersPage does.
  - The privacy notice is always visible above Save, and is not hidden behind a disclosure.
  - Save sends `PUT /api/admin/search`. A 400 shows the server's sentence under the field.
- **The agent page** shows a tool's `note` in muted text under its name. Ticking stays allowed: the tick is kept, and
  takes effect once search is set up.

- [ ] **Step 1: Failing tests:**
  - `AdminToolsTests.web_search_says_how_to_turn_it_on_until_it_is_set_up`, and its control:
    `…and_says_nothing_once_it_is`.
  - `SearchCard.test.ts`:
    - `shows_the_key_field_for_brave_and_the_address_field_for_searxng`.
    - `never_puts_the_key_in_the_field`.
    - `the_notice_is_always_shown`.
    - `off_saves_off`.
    - `a_400_shows_its_sentence`.
  - `AgentsPage.test.ts`: `a_tools_note_is_shown_under_its_name`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** the Web class, `pnpm test && pnpm typecheck` → PASS.
  Sampled mutation: drop the note → its test goes red.
- [ ] **Step 5: Commit** `feat(admin): the Web search card, and how to turn search on from the agent page`.

**Shapes:** wolverine-http-return-types ("Data: the record itself") for the listing.

**Delete:** nothing.

---

### Task 6 [Sonnet; a Pi candidate]: Docs

Why last: the release note describes what merged.

**Files:**
- `docs/release-0.1.0.md`:
  - Under "In", "Agents that do things, safely", add the line from Copy ("Release note").
  - Under "Later", 0.3, change "MCP client and `web_search`." to "MCP client."
  - If `v0.1.0` has been tagged before this task, the line goes under 0.2 instead, and the PR says so.
- `docs/superpowers/plans/2026-11-11-m1c-1-sandbox-and-workspaces.md`: add one note, and rewrite nothing. The note goes
  under the "M1c-2 — the MCP client and `web_search`" heading (`:1301`), after its first line:
  > **Amended 2026-11-18:** `web_search` shipped on its own (`2026-11-18-web-search-slice.md`): Brave's Search API or a SearXNG
  > server over plain HTTP, one org setting, no MCP. Parallel's keyless MCP endpoint is not used: its own docs scope it to light,
  > personal use. Its bullets on `ISearchProvider` "chosen per circle" and the Parallel default are superseded; the rest of M1c-2
  > (the MCP client) stands.
- The same file, `:23`: one sentence appended: "(Superseded: see the amendment under M1c-2.)"

- [ ] **Step 1:** Make the three edits. **Step 2:** `git diff --stat` shows two files. **Step 3: Commit**
  `docs: web_search ships on its own; release note and the M1c-2 amendment`.

---

### Task 7 (optional, after deploy) [Opus, run by the controller with the owner's key]: One live probe

Kept apart from the suite on purpose. No test in the suite reaches a real service, and this probe is not a test.

- **Shape check (Brave),** on APPSVR2, with the key in a file only the owner's user can read. The key is never in a
  command line, an environment dump or the transcript:
  `curl -s -G https://api.search.brave.com/res/v1/web/search --data-urlencode q='meshstead probe' -d count=2 -H @<(printf 'X-Subscription-Token: %s\n' "$(cat ~/.config/meshstead/brave-key)") -H 'Accept: application/json' | jq '{web: (.web.results[0] | keys)}'`.
  It prints only the field names of the first hit. They must include `title`, `url` and `description`, matching Task 1's
  fixture. If they differ, the fixture and the adapter change in a fix PR.
- **Shape check (SearXNG)**, when one runs:
  `curl -s 'http://<server>/search?q=meshstead+probe&format=json' | jq '.results[0] | keys'`. It must include `title`,
  `url` and `content`.
- **In the app:**
  1. The admin saves the key on the Providers page.
  2. In a private chat: "Search for the SearXNG documentation and open the first result."
  3. Expect one search, one fetch, and no card.
  4. Then turn search off. The next reply is not offered the tool.
- Record in the PR: the date, the field names seen, and the outcome. Never the key or the result text.

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| Providers page, card title | Web search |
| Card description | Lets agents search the web with web_search. Off until a service is chosen here. |
| Card notice, always shown | The words of each search are sent to the service chosen here. No name, account or chat is sent with them. That service's own terms apply to the searches. |
| Select label · options | Service · Off · Brave Search API · SearXNG (a server of your own) |
| Brave key field · its help | API key · From the Brave Search API dashboard. Its free plan includes a monthly credit; searches past it are charged to that account. |
| SearXNG address field · its help | Server address · The address of a SearXNG server, such as http://searxng:8080. Its settings must allow the json format. |
| Key placeholder | •••• {last4} |
| Button · toasts | Save · Web search saved. · Web search turned off. |
| 400: kind | Choose Brave, SearXNG or off. |
| 400: no key | Brave needs an API key. |
| 400: short key | A key is at least 8 characters. |
| 400: address | A SearXNG server's address is a full http or https address, with no name, password, query or fragment in it. |
| Agent page, under `web_search` while off | Not set up yet: an admin can choose a search service on the Providers page. |
| Tool description (the model and the picker) | Searches the web and returns up to 10 results, each with a title, an address and a short extract. Use it to find pages, then read one with web_fetch. The search words are sent to a search service, so put no private details in them. |
| Tool parameter `query` · `count` | The words to search for. · How many results, 1 to 10 (5 if not given). |
| Result, no hits | No results for this search. |
| Fails: no query | web_search needs a query: the words to search for. |
| Fails: too long | web_search won't send a search over 400 characters. |
| Fails: a key | web_search won't send a search that carries something shaped like a key or token. |
| Fails: can't check | web_search couldn't check the search for keys, so it didn't send it. |
| Fails: not set up | Web search isn't set up on this server. An admin can set it up on the Providers page. |
| Fails: key unreadable | The search service's key can't be read. An admin needs to enter it again on the Providers page. |
| Fails: KeyRefused | The search service refused this server's key. An admin needs to check it on the Providers page. |
| Fails: Limit | The search service's limit has been reached for now. Try again later, or answer without searching. |
| Fails: Down | The search service didn't answer. Try again in a moment, or answer without searching. |
| Fails: Unreadable | The search service sent an answer web_search couldn't read. |
| Fails: FormatOff | The SearXNG server refused to answer in JSON. Its settings need the json format turned on. |
| Release note (0.1.0 "In") | Web search: `web_search`, through Brave's Search API (with a key from Brave) or a SearXNG server of your own. Off until an admin chooses a service; the admin page says that the words of each search are sent to it. Its results' addresses can be opened without an approval card. |

## Tests to run

- Per task: the classes named in its Step 2 and Step 4, then the **full Web suite** before every commit.
- The web app (`pnpm test && pnpm typecheck`) for Task 5.
- Always through `remote-test.sh` on APPSVR2, in the foreground. One run at a time per worktree.
- Codegen on a scratch copy after Tasks 2 and 3, both exit 0.
- A reviewer re-runs every **(full proof)** mutation of Tasks 2, 3 and 4 on their own copy (T3), and samples Tasks 1 and 5.

## Alternatives considered: searching through a browser

The owner: "agent-browser is a good answer there... or headless chromium if needed."

**What was read** (2026-11-17):
- **agent-browser's README,** `github.com/vercel-labs/agent-browser`. The ideas note lists it as unverified. It is a
  Vercel Labs project, Apache-2.0, "Browser automation for AI agents".
  - It is a native Rust CLI. Each command goes to a background daemon that drives the browser over the Chrome DevTools
    Protocol.
  - It downloads "Chrome for Testing" (`agent-browser install`; on Linux, `--with-deps` adds system libraries).
  - Commands are `open`, `snapshot -i` (an accessibility tree with refs such as `@e1`), `click`, `fill` and `screenshot`.
  - A headless daemon stops after an hour idle.
  - **It has no search command.** To search with it, an agent would drive a search engine's results page.
  - The README says nothing about CAPTCHAs or bot detection, and shows no release version.
- **Google's `robots.txt`** disallows `/search` for every agent. DuckDuckGo's `robots.txt` could not be fetched from here.

| | API `web_search` (this slice) | agent-browser in a workspace | Headless Chromium via Playwright |
|---|---|---|---|
| **Where it runs** | The core, one HTTPS call | The sandbox. **The sandbox has no network today** (`SealFlags.cs:100`); egress is designed (`2026-11-16-sandbox-egress-design.md`), not built | The sandbox, for the same reason. In the core it would put agent-driven page scripts beside the database credentials, which breaks the seal model (main §6.4) |
| **Setup friction** | One key, or one SearXNG address | A browser in the workspace image (Chrome for Testing plus its libraries: hundreds of MB, not measured). Today's 1,024 MB and 256-pid workspace limits are untested with Chrome | Same, plus the Playwright runtime and a new package if driven from .NET |
| **Engine terms** | The service's own terms, accepted with its key | Driving Google's results page goes against its `robots.txt`. Automated searches on engines are commonly met with CAPTCHAs and blocks (not verified per engine here) | Same |
| **Reliability, speed** | One call, about a second; a plain fault sentence | Browser start, render and snapshot, several seconds; fails whenever an engine changes its page or challenges the request | Same |
| **Token cost** | At most 8,000 characters for up to 10 hits | An accessibility snapshot of a results page is far larger than 10 hits (not measured) | Same, or more with screenshots |
| **Injection surface** | Titles, addresses and snippets, as untrusted data | Whole pages with scripts, forms and buttons. The 0.3 plan says anything that submits (a form, a purchase, a message) asks first | Same |
| **What only it gives** | | JavaScript-heavy pages `web_fetch` cannot read (many shopping pages render prices in the browser), and interaction | Same |

**Conclusion (default; the owner can override).** Ship the API-based `web_search` first: it is small and works from the
core today. A browser is worth having for what an API cannot do, which is reading pages that are built in the browser
and acting on them. It is not the way to search. Build it as a separate, later slice that rides on the workspace egress
work, with agent-browser as the first candidate to evaluate then. Being a CLI, it may need no Meshstead tool at all:
once a networked workspace image carries it, the agent drives it through `terminal`, and the egress rules and the
"submits ask first" rule govern what it does. This slice is not widened.

## Deferred (not this slice)

- **The MCP client** (M1c-2). `web_search` no longer needs it.
- **A browser tool** (the alternatives above). It comes after workspace egress.
- **Parallel's REST adapter.** It is one file behind `ISearchProvider` if the owner wants it.
- **Step-up and a notice to the other admins when search is turned on.** Neither exists for anything yet; model keys have
  neither. The `OrgAudit` row is the trail until they do.
- **A per-org daily search ceiling in the server file.** The service's own account limits are the ceiling for now, and the
  Limit sentence tells the model. Add it if usage shows a runaway.
- **Search in the docs site's "Running it" pages.** Covered by the 0.1.0 docs-site item.

## What was deliberately not built, and why

- **The MCP client.** No shipped service needs it (see "The provider decision").
- **Per-circle (per-room) providers.** The owner's rule is one org setting. Search has no per-room data to protect: the
  query goes to the service the admin chose, for every room alike.
- **Result caching.** Brave and Parallel restrict storing results beyond what the app needs to run, and a cache is a
  second store of outside content.
- **Several providers at once, or fallback between them.** That would be two sets of terms, two privacy notices and an
  ordering rule, for a rare outage that the Down sentence already tells the model about.
- **A search-results card or a citations UI.** Results are a tool result, shown as one today. Cards are the 0.2
  result-cards item.
- **A configuration-file setting.** Tunables live in the UI. No ceiling is needed yet (Deferred).
- **A platform-prompt line.** The tool's description says what it does and that the words leave the install, and the
  existing tool-results rule covers its results.
- **A new approval kind, or any card.** A search is a read whose destination is fixed by the admin.

## What can we delete?

- Nothing in code today. The slice adds one tool, one document and two routes.
- In the plans: the M1c-2 outline's two bullets on `ISearchProvider` "chosen per circle" and the Parallel MCP default.
  They are superseded by Task 6's note, not rewritten.
- In the release doc: "`web_search`" from 0.3.
- Not added:
  - a tool source or a runtime registry;
  - an availability interface (the offer filter is one line keyed by name, as `JobTools.OfferedTo` is);
  - a second secret store;
  - a config section;
  - a results card;
  - a cache;
  - a search-specific approval;
  - a prompt block.

## Decided in this plan (default; Jeff can override)

1. **Brave's Search API first, SearXNG as the one alternative. Parallel is not shipped.** Its free MCP endpoint is
   scoped to personal use, and its keyed API trains on queries.
2. **Off until an admin chooses a service.** The card says the words of each search leave the install.
3. **One org setting, on the Providers page,** stored like model keys and audited when it changes.
4. **No card for a search,** in any room. Its result addresses count as seen in shared rooms too (see "Shared rooms and
   the authority design").
5. **A result address that repeats the query is dropped,** and the query is never echoed, so a search cannot launder a
   composed address.
6. **The search service may be on the LAN.** The admin chooses it, as with a model provider. `web_fetch`'s LAN guard does
   not apply to it.
7. **The tool stays tickable while search is off.** The agent page says how to turn it on, and the tick takes effect at
   the next step once it is on.
8. **The browser is a later slice** on workspace egress, with agent-browser evaluated first.

**Owner rulings this plan applies:**
- "Every chat bot on the planet can go search for things online."
- Scheduled jobs need no special switch.
- One org setting, with tunables in the UI.
- Floors only for other people's privacy and secrets.
- "Agent-browser is a good answer there... or headless chromium if needed." This is answered in "Alternatives
  considered".

## Questions for the owner

1. **Brave or Parallel as the first service.** Brave has better privacy terms and the smaller adapter. Parallel has about
   five times the free allowance, and is the service named in 2026-11. The swap is one adapter file.
2. **Storage terms.** Brave allows only "transient storage needed to run" the app. Meshstead keeps tool results in chat
   history. Accept that reading, or ask Brave? It is the operator's account and terms in every install. The card says
   "That service's own terms apply".

## Risk, and what was not verified

The risk is moderate and sits in one place: a model-composed query now leaves the install for a service the admin chose.
- **Held keys** are scrubbed before any tool sees them, and refused again by the tool.
- **Key shapes** are refused.
- **No identity is sent.** The adapter has no `TurnContext` to send it from.
- **The words a model writes into a query** can still carry a room's private details to that service. This is accepted
  in the same way the conversation itself goes to the model provider. The admin is told on the card, and the tool's
  description asks the model to keep private details out.
- **Results become seen addresses.** The repeat rule and the "never echo" rule are what keep that from laundering a
  composed address. A service that builds result addresses from only part of the query (one word of it) is not caught,
  and could carry that word to another host. The exposure is a word the model already chose to send to a search service.

**Not verified,** because no code was built or run for this plan and no key was used:
- the JSON field names of SearXNG's answer (`results[].title`, `url`, `content`). They are not on the page read; Task 7
  checks them;
- Brave's and SearXNG's status codes for a bad key, a quota and a disabled format, which no page read lists;
- Brave's maximum query length (400 characters is this plan's own cap);
- whether the free credit needs a card in every region;
- result quality for either service;
- Chrome's size and memory in the workspace image;
- whether engines block agent-browser in practice;
- DuckDuckGo's `robots.txt` (it could not be fetched);
- that `LoadedTurn` accepts a non-positional init property without touching its other construction sites (Task 4 checks
  this, and stops and reports if not).

Hindsight was not searched before naming the tests.
