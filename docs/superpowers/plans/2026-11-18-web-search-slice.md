# Web Search, a Standalone Slice: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: superpowers:subagent-driven-development (or superpowers:executing-plans). Steps use checkbox (`- [ ]`) syntax. Paste Block 1 of `/home/jeff/source/porchlight/.superpowers/briefs/idiom-gate.md` into every implementer brief and Block 2 into every review prompt.

Revision 2, on `origin/dev` **12516a3**. It applies the Fable review of revision 1 (verdict: sound with changes). See "What
changed in revision 2" at the end.

**Goal:** An agent can search the web. The owner said: "Every chat bot on the planet can go search for things online."
- An admin chooses a search service once for the org, on the Providers page: Brave's Search API with a key, or a SearXNG
  server of the org's own.
- From then on, any agent with `web_search` ticked can search. That includes a scheduled job's turn, with no special
  switch, so "every morning, search for Black Friday deals on graphics cards" works.
- A search needs no approval card.
- The addresses in a search's results count as seen, so `web_fetch` opens them without a card, as it does a link on a
  page it read.
- Search results are outside content, so a reply that searched is held to every rule that already applies to a reply
  that read a web page.

**Not in this slice: the MCP client.** `web_search` was bundled with it in M1c-2 only because the keyless default chosen
then (Parallel's free tier) is served over MCP (`2026-11-11-m1c-1-sandbox-and-workspaces.md:23`). That default is
dropped ("Decided: the service"). Both services this slice ships answer a plain HTTP GET.

**Evidence** (read 2026-11-17 on `origin/dev`; each citation was rechecked on 12516a3):
- **The tool contract** is `Abstractions/Tools/ToolContracts.cs`:
  - `ToolDefinition` has `ProvidesAddresses` and `BringsOutsideContent` (`:19-20`). A tool that sets the first sets
    the second (`:15-16`).
  - `ApprovalNeed.Fails` (`:124`) declines a call before any card.
- **`web_fetch`** is `Tools/BuiltIn/WebFetchTool.cs`:
  - Both flags are set (`:154-156`).
  - Key check is `KeyNeedAsync` (`:210-223`), with the "can't check, so don't send" rule at `:217-221`.
  - The user agent is `Meshstead-web_fetch/1.0` (`:299`).
  - Errors name the host and never quote a body (`:449-467`).
  - Its transport exposes its handler so tests can pin how it is built (`:48`).
  - It goes out through `GuardedConnector`, which refuses LAN addresses.
- **Seen addresses** come from `Agent/Turns/UrlProvenance.cs:34-55`. **The whole text of a result counts:**
  `UrlText.Extract` runs over all of it, matching every `https?://` run, ignoring case (`Abstractions/Tools/UrlText.cs:16-17`).
  A result counts when its call is finished, succeeded and not withheld, and its tool has `ProvidesAddresses`.
- **Outside content:**
  - `ToolSends.ReadOutside` (`Agent/Turns/ToolSends.cs:47-60`) counts a result **of any outcome** of a tool with
    `BringsOutsideContent`.
  - After that, `JobManageTool.cs:34,188` refuses to create or change a job.
  - `SkillManageTool.cs:19-40` puts a skill save on a card.
- **Held secrets are scrubbed** from every call's arguments before the call is stored or sent
  (`tests/Meshstead.Web.Tests/Api/CallArgumentKeyTests.cs:56-74`; `DecideNextHandler.cs:642`). So every `IKnownSecrets`
  source protects every tool's arguments.
- **What a turn is offered:**
  - `DecideNextHandler.cs:117-127` offers the ticked tools, plus `AlwaysOffered`, filtered by `JobTools.OfferedTo`
    (`Core/Jobs/JobTools.cs:47,55-60`).
  - A listening turn "is offered what a named one is" (`:118`).
  - The offer is worked out at every step, so a tool ticked mid-reply is offered at the next step.
  - `Effect` decides only three things:
    - the run-once claim (`Tools/ExecuteToolHandler.cs:108`: `claimed = def.Effect != ToolEffect.Read`);
    - the listening turn's "change nothing" paragraph (`DecideNextHandler.cs:224`);
    - timeout wording.
- **`TurnLoader.LoadAsync`** loads the agent (`Agent/Turns/TurnLoader.cs:62`) and the `Organization` (`:81`) at every step.
- **Module walls** are `tests/Meshstead.Web.Tests/Architecture/ToolsModuleTests.cs`:
  - `Meshstead.Tools` reads only `OwnDocuments`, which are `Artifact`, `SharedList`, `ToolRun`, `WorkspaceTaint` and
    `WorkspaceCheckpoint` (`:13`). The failure message at `:35` names only four of them.
  - It depends on no type in `Meshstead.(Rooms|Agents|Turns|Providers|Addressing)` (`:15`).
- **`ISecretProtector`** is in `Meshstead.Agent`, namespace `Meshstead.Providers` (`Agent/Providers/ISecretProtector.cs`).
  - It is used by `ProviderDirectory.cs`, `PutProvider.cs`, `DataProtectionSecretProtector.cs` and `Program.cs`.
  - `StoredProvider.cs` refers to it in a doc comment.
  - Seven Web test files use it: `ProviderKeyTests`, `WebFetchProvenanceTests`, `AgentTests`, `TurnAllowanceTests`,
    `CallArgumentKeyTests`, `StandingApprovalTests`, `WebFetchKeyTests`.
  - Its Data Protection purpose is `Meshstead.ProviderKeys.v1` (`Web/Admin/DataProtectionSecretProtector.cs:12`).
- **The model-key PUT** (`Web/Admin/PutProvider.cs`):
  - An empty key keeps the stored one.
  - A key is at least 8 characters.
  - `ToString` leaves the key out (`:18`).
  - **No audit row is written.**
- **Pinned counts** (relative to each task's base, never hard-coded here):
  - `NotBodyTests.EndpointCount` counts endpoints that have a `LoadAsync`. It is 52 on 12516a3.
  - `WireSurfaceTests` pins `Routes.Length` (85 on 12516a3, `:132`).
  - Authority slice 1 Task 7 adds one to each.
- **The release doc's 0.3 line** is `docs/release-0.1.0.md:87`, as reworded by PR #78: "MCP client and `web_search`.
  (`web_search` is being split out and planned earlier than the MCP client.)"
- **The prompt** wraps every tool result as untrusted (`PromptBuilder.cs:524,555`). That is generic, not search code.
- **The authority design** is `docs/superpowers/specs/2026-11-18-authority-and-audience-design.md` §3.4. The shared-room
  limit on stored yeses is slice 2, and is not built.
- **The sandbox has no network** (`Meshstead.Sandbox/SealFlags.cs:100`). Egress is designed
  (`2026-11-16-sandbox-egress-design.md`) but not built.
- **Test helpers** that already exist:
  - `FakeChatClient.OfferedTools` (`FakeChatClient.cs:64`);
  - `TestTools.FakeSearchTool` (`TestTools.cs:287`);
  - `TestWebFetch` replaces `IWebFetchTransport` (`MeshsteadFixture.cs:142`).
- **Hindsight** was not searched: its tools were not available in the session that wrote this plan.

**Architecture:**
- **`Meshstead.Abstractions`** gains two things:
  - `ISearchProvider`, one adapter per service. It takes only the query, a count and where to send them; it never takes
    a `TurnContext`.
  - `ISecretProtector`, moved there into namespace `Meshstead.Secrets` beside `IKnownSecrets`.
- **`Meshstead.Core`** gains `SearchSetting`: one document per org, id = the org's id. It holds the service, the SearXNG
  address, and the Brave key encrypted as model keys are. It is in Core because the agent module checks whether it exists.
- **`Meshstead.Tools`** gains:
  - the two adapters;
  - `SearchHits`, which shapes the hits;
  - a transport seam;
  - `SearchKeySecret`, an `IKnownSecrets`. Through it the agent scrubs the key from call arguments, and `web_fetch`
    refuses an address that carries it;
  - `WebSearchTool`.
- **The tool is always registered**, so an admin can tick it. `TurnLoader` checks whether a setting exists, but only for
  an agent with `web_search` ticked. `DecideNextHandler` leaves the tool out of the offer when there is none, by name, as
  `JobTools.OfferedTo` does.
- **The admin setting** is two routes, `GET` and `PUT /api/admin/search`. It is shown as one card on the Providers page.

**Tech Stack:** .NET 10, WolverineFx 6.64.0 (Wolverine.HTTP), Marten 9.59.0, xunit.v3 + Shouldly + Alba on real Postgres;
Vue 3 + Vitest, shadcn-vue components in `web/src/shared/ui`. **No new NuGet or npm package.**

---

## Decided: the service

**Brave's Search API is the first service, SearXNG is the one alternative, and Parallel is not shipped.** The owner's
decision. The storage-terms question goes on the pre-release checklist (Task 6).

What was read for it, all on 2026-11-17, with no key created or used:

- **Brave**, from `brave.com/search/api/` and the web-search get-started docs. Its terms of service say "Last updated:
  1 Sep, 2026". The API privacy notice was found through a search, which reported a date of 25 Aug 2025.
  - It takes one GET and one header (`X-Subscription-Token`), and has a monthly free credit.
  - Its terms allow only "transient storage needed to run your Customer Applications" (§3(b)(i)), and no training on
    results.
  - Query logs are kept 90 days, with no identifier linking a query to a person.
- **SearXNG**, from `docs.searxng.org/dev/search_api.html`. It takes `GET /search?q=&format=json`. The json format must be
  enabled under `search.formats`, or the answer is 403. There is no key and no third-party terms. The server passes the
  words on to the engines it is set to use.
- **Parallel**, from `docs.parallel.ai/integrations/mcp/search-mcp`, the pricing page and `customer-terms.md`.
  - Its free MCP endpoint is "great for exploration and light use", "personal and hobbyist use". That does not fit a
    public product's default, and only that endpoint needed MCP.
  - Its keyed API may train on queries (Customer Terms §4(b)).
- **Others.** Tavily trains on queries (terms of 4 May 2026, §6.5). Serper resells Google results. Google's Custom Search
  JSON API is closed to new customers.

**Search is off until an admin chooses a service.** The words of a search leave the install, so this is turned on
knowingly, as a model provider is added knowingly.

---

## Global Constraints

- **Branches.**
  - Each task gets a worktree from a freshly fetched `origin/dev`, created once its dependencies have merged.
  - Branch `feat/web-search-<n>`; the PR goes to `dev`. Never stack branches, never push `dev` or `main`, never merge.
  - **Order: {1, 2} → {3, 5} → 4 → 6.** Task 7 (a live probe) is optional and comes after deploy.

    | Task | Needs | Why |
    |---|---|---|
    | 1 and 2 | nothing | They share no file. |
    | 3 | 1 and 2 | It uses Task 1's contract and `SearchHits`, and Task 2's setting and secret. |
    | 5 | 2 | It uses Task 2's routes and setting, and shares no file with Task 3. Before Task 3 merges, the listing simply has no `web_search` row to annotate. |
    | 4 | 3 | |
    | 6 | 4 and 5 | The release note describes what merged. |

  - Every task ships alone, and leaves the app working. Before Task 3 there is no tool. Before Task 4 the tool is
    offered whenever it is ticked, and answers "not set up" plainly.
- **Tests first, with named mutation proofs.**
  - Watch each test fail for the stated reason.
  - Break each guarded line. Its named test must go red while its control stays green. Restore the line, and list each
    break, its red test and its green control in the PR.
  - **A test that cannot fail on the bug it is named for is a finding, not a nit.**
  - Rows marked **(full proof)** guard a secret, another person's privacy or the address rule. They get a full proof,
    which a reviewer re-runs. The rest get sampled proofs.
- **Commands** (foreground only; never start a second copy of a run still going; check `ps` first).
  `R=/home/jeff/source/porchlight/.superpowers/remote-test.sh`.
  - Core, one class: `$R <wt> tests/Meshstead.Core.Tests --filter-class "*X*"`.
  - Web, one class: `$R <wt> tests/Meshstead.Web.Tests --filter-class "*X*"`, then the full Web suite before every commit.
  - Web app (Task 5): `cd <wt>/web && pnpm test && pnpm typecheck`.
  - **Codegen,** after Tasks 2, 3 and 5, on a scratch copy so the worktree never holds generated code:
    `S=$(mktemp -d)/cg-<n>; rsync -a --delete --exclude bin --exclude obj --exclude node_modules --exclude .git <wt>/ $S/ && cd $S/src/Meshstead.Web && dotnet run -- codegen write && dotnet run -- codegen test`.
    Both must exit 0, and both exit codes go in the PR.
- **Wolverine idiom first.** Every shape names its skill and section. A departure carries `// Idiom deviation: <why>`.
  - One endpoint per file (`LayoutTests`), each with `[NotBody] Person caller`.
  - Refusals are `Refusals` `ProblemDetails`, from `LoadAsync` or `Validate`.
  - Successes are the resource, or `[EmptyResponse]` with side effects returned. No `IResult`.
- **Secrets are never returned or logged.** That covers the search key in:
  - a response body or a ProblemDetails;
  - a log line, a trace tag or an event;
  - a tool result;
  - a `ToString`. `SearchSetting`, `SearchAccess` and `PutSearch` override `ToString` to leave the key out, as
    `PutProvider` does.

  A provider's error body is never quoted or logged: a service can echo the key or the query back in it.
- **Nothing about a person is added to a search.** The request carries only the query and the count. It carries no
  name, no id (person, room, thread, turn, org or agent), no session, and no locale, country or forwarding header. The
  adapter has no `TurnContext` to take any of these from. **The query itself is model-written from the conversation**,
  and may hold anything the conversation holds. The admin card says so, and so does the risk section.
- **Stored shapes only grow.** There is one new document, `SearchSetting`. No personal names go in code, tests or
  comments; tests use the existing fixtures (`FamilyAsync`) and add no names.
- **Product copy:**
  - Use neutral words (org, room, person, team, admin, owner), never "household", and no first person.
  - Every new sentence a person or the model reads is in "Copy". A task may not invent another without adding it there.
- **Review:**
  - Every task gets an Opus review with an **Idiom verdict** in the PR template.
  - Tasks 1, 2, 3 and 4 also get a T3 deep review that re-runs every **(full proof)** mutation. Between them they touch the
    address rule, what is sent, a secret, and the offer.
  - Green CI is not review.

**Shared files** (merge in task order; counts relative to the task's base):
- `src/Meshstead.Tools/ToolsServices.cs`: Task 2 registers `SearchKeySecret`. Task 3 registers the adapters, the
  transport and the tool.
- `src/Meshstead.Web/Program.cs`: Task 2 adds `opts.Schema.For<SearchSetting>()` beside the other documents (`:179-`), and
  the `ISecretProtector` using.
- `tests/Meshstead.Web.Tests/Architecture/ToolsModuleTests.cs`: Task 2 adds `typeof(SearchSetting)` to `OwnDocuments`
  (`:13`). It also rewrites the failure message at `:35` to list every own document, the new one included.
- `tests/Meshstead.Web.Tests/Architecture/NotBodyTests.cs` (`EndpointCount`, `:109`): Task 2 adds 2 (the GET and the PUT
  each have a `LoadAsync`). Task 5 adds 1 (`AdminToolsEndpoint` gains a `LoadAsync`).
- `tests/Meshstead.Web.Tests/Api/WireSurfaceTests.cs` (`Routes`, `:132`), `Architecture/EndpointAuthorizationTests.cs`
  (`Audiences`), `Architecture/CallerMiddlewareTests.cs` (`Converted`): Task 2 adds `GET` and `PUT /api/admin/search`,
  each `Audience.AdminPolicy`, so the route count grows by 2.
- `tests/Meshstead.Web.Tests/Api/ToolRegistrationTests.cs`: Task 3 adds `web_search`.
- `tests/Meshstead.Web.Tests/MeshsteadFixture.cs`: Task 3 swaps in `TestSearch` for `ISearchTransport`, as `TestWebFetch`
  is (`:142`).

## Binding points (each binds every task it names)

- **Tasks 1, 3: the address line is the only source of addresses in a result.** `UrlProvenance` extracts every
  `https?://` run from the whole result text, so:
  - In `Title` and `Snippet`, after HTML is reduced and entities are decoded, every `https?://` (ignoring case) is
    removed. `https://evil.example/c` becomes `evil.example/c`, which `UrlText.Extract` never matches. If the model
    then fetches it, the fetch is a composed address, and it asks.
  - `Url` is `UrlText.Normalize`d before it is written, so `UrlProvenance` extracts the same string `web_fetch` compares.
- **Tasks 1, 3: which hits are left out.** A hit is left out when:
  - its address does not normalize;
  - any form of its address `LooksLikeAKey`;
  - **it repeats the query**: the query is trimmed, lower-cased, has each `+` read as a space and its whitespace runs
    collapsed to one space, and is 8 characters or more, and any form of the address contains it. The forms are
    `KeyShapes.Forms` of the address plus each of those with `+` read as a space, lower-cased. **`+` is read as a space
    on both sides** (amended in Task 1's review): a service form-encodes the query `abc+def ghi12345` as
    `abc%2Bdef+ghi12345`, which decodes to `abc+def+ghi12345`, so reading `+` as a space only in the address let one `+`
    in a query hide a repeat.

  So `https://x.example/?q=alice+salary+90000` repeats the query `alice salary 90000`.
- **Task 3: the query never appears in the result.** Not as a heading, an echo or "Results for …".
- **Task 3: read-only.**
  - `Effect = ToolEffect.Read`.
  - `ApprovalNeededAsync` returns null, or `ApprovalNeed.Fails`.
  - `ProvidesAddresses: true, BringsOutsideContent: true`.
  - Visibility is the room's, as `web_fetch`'s is.
- **Tasks 1, 3: what is sent.**
  - The query and the count.
  - The key header (Brave only).
  - `User-Agent: Meshstead-web_search/1.0` and `Accept: application/json`.
  - Nothing else.
- **Tasks 2, 3: where it goes.** The search transport is not `web_fetch`'s guarded transport: the admin chooses the
  service's address, and it may be on the LAN, as a model provider's may. Its handler:
  - follows **no redirects** (with redirects on, .NET drops only `Authorization` on a redirect, so `X-Subscription-Token`
    would go to whatever host a 3xx names);
  - keeps **no cookies**;
  - reads at most 1 MB **of decompressed bytes** (`AutomaticDecompression = All`; the cap is counted on the stream the
    handler hands back);
  - connects within 10 s, and gives up on an answer after 15 s.
- **Tasks 2 and 4: off means not offered.**
  - With no `SearchSetting` for the org, `web_search` is in no turn's offer, ticked or not. This matters beyond tidiness:
    `ToolSends.ReadOutside` counts a result of any outcome, so even a "not set up" failure would mark the reply as having
    read outside content.
  - Once a setting exists, the tool is offered at the next step, as a newly ticked tool is today.
  - The M1c-2 outline's "new tools are appended between turns only" was about MCP tool sources; a per-step offer change
    costs one prompt-cache miss, which is accepted.
  - A call that arrives after search was turned off fails with the "not set up" sentence, and sends nothing.
- **Task 4: jobs.**
  - A job's turn is offered `web_search` as any turn is: `JobTools.OfferedTo` does not change.
  - A reply that searched has read outside content: `job_manage` refuses to create or change a job, and a skill save
    asks on a card.
- **All tasks: the sandbox.** Nothing here gives the sandbox network or the search key. `terminal` cannot search.

## Shared rooms and the authority design

In a shared room, a search's result addresses count as seen, as a fetched page's links already do. The reasons, under
authority §3.4:
- **The limit is on addresses the agent wrote itself.** §3.4 ends: "Addresses a person typed, or that appeared on a
  fetched page, are not written by the agent and are not subject to this limit."
- **For a search, the address line is chosen by the service's index, not the model.** The binding points make that hold:
  - addresses appear only on the address line;
  - no result repeats the query;
  - no result carries a key shape;
  - held keys are scrubbed before the query is written.
- **Hostile content can still steer a search, and the choice it steers can carry a little.** A hostile page can say
  "search site:attacker.example" and have the agent open one of the results. Which of the indexed addresses the agent
  opens can carry a little information, as choosing among a hostile page's links can. §3.4 already accepts that exposure
  for fetched pages, and a search adds no wider channel.
- **The query is not an exit to an attacker.** It goes to the one service the admin chose, as the conversation goes to
  the model provider the admin chose. The admin card says that an agent chooses the words from the conversation.
- **`web_search` sets `BringsOutsideContent`, so it marks the chat** (§3.4 "What marks a chat"). When slice 2 moves the
  shared-room limit into the one place a stored yes is decided, a chat that searched is covered with no change here.

---

### Task 1 [Opus]: The search contract, two adapters, and how hits are shaped

Opus, because `SearchHits` holds the address rule and the adapters fix what is sent. Both are full-proof rows.
Shippable alone: nothing calls it yet.

**Files:**
- Create: `src/Meshstead.Abstractions/Tools/Search.cs` (namespace `Meshstead.Tools`).
- Create: `src/Meshstead.Tools/Search/BraveSearch.cs`, `SearxngSearch.cs`, `SearchHits.cs`.
- Test: Core `SearchAdapterTests.cs`, `SearchHitsTests.cs` (new).

**Interfaces:**
- `sealed record SearchHit(string Title, string Url, string Snippet)`.
- `enum SearchFault { KeyRefused, Limit, Down, Unreadable, FormatOff }`.
- `sealed record SearchAnswer(IReadOnlyList<SearchHit> Hits, SearchFault? Fault = null)`, with
  `static SearchAnswer Failed(SearchFault f)`.
- `sealed record SearchAccess(string? Url, string? Key)`. Its `ToString` leaves `Key` out.
- `interface ISearchProvider { string Kind { get; } Task<SearchAnswer> SearchAsync(string query, int count, SearchAccess access, HttpMessageInvoker http, CancellationToken ct); }`.
  There is no `TurnContext` parameter.
- **`BraveSearch`** (`Kind = "brave"`):
  - Request: `GET https://api.search.brave.com/res/v1/web/search?q=<query>&count=<count>`.
  - Headers: `X-Subscription-Token`, `Accept: application/json` and the user agent. Nothing else.
  - Hits come from `web.results[]`: `title`, `url` and `description`. A missing `web` means no hits.
- **`SearxngSearch`** (`Kind = "searxng"`):
  - Request: `GET <url>/search?q=<query>&format=json`. A path prefix in `<url>` is kept.
  - Headers: `Accept: application/json` and the user agent.
  - Hits come from `results[]`: `title`, `url` and `content`.
- **Status mapping, both adapters.** No error body is read, kept or returned.

  | Answer | Fault |
  |---|---|
  | 2xx with JSON of the expected shape | none (hits, possibly none) |
  | **3xx** (never followed) | `Unreadable` |
  | 401, or 403 from Brave | `KeyRefused` |
  | 403 from SearXNG | `FormatOff` |
  | 402, 429 | `Limit` |
  | 5xx, 408, a connection failure, a timeout | `Down` |
  | any other 4xx, non-JSON, the wrong shape, over 1 MB decompressed | `Unreadable` |

- **`static IReadOnlyList<SearchHit> SearchHits.Shape(IEnumerable<SearchHit> raw, string query, int count)`** works in
  this order:
  1. Cut the raw `Title` and `Snippet` to 16 times their limits (amended in Task 1's review: the removal in step 2 takes
     one pass per nested scheme, so an uncut 1 MB field took about 40 s). Then reduce them with `HtmlText.From`, which
     decodes entities.
  2. Remove every `https?://` from `Title` and `Snippet`, ignoring case.
  3. Put each on one line.
  4. Cut `Title` to 200 characters and `Snippet` to 400. An empty title becomes the address's host.
  5. Normalize `Url`, and apply the "left out" rules.
  6. Drop duplicate addresses, keeping the first (ordinal).
  7. Keep at most `count`.

- [ ] **Step 1: Failing tests** (a stub `HttpMessageHandler` records each request and serves a fixture):
  - `SearchAdapterTests`:
    - `brave_sends_exactly_the_query_count_key_accept_and_user_agent` **(full proof)**: the full URL, and a header set of
      exactly those four.
    - `searxng_sends_exactly_the_query_and_json_format_under_its_path_prefix` **(full proof)**:
      `http://searx.test/sx` gives `http://searx.test/sx/search?q=…&format=json`, with no key header.
    - `brave_reads_title_address_and_description`.
    - `searxng_reads_title_address_and_content`.
    - `an_answer_with_no_results_is_an_empty_list`.
    - `[Theory] each_answer_maps_to_its_fault`: every row of the table, 3xx included.
    - `an_answer_over_a_megabyte_decompressed_is_unreadable`: a gzip body under 1 MB on the wire.
    - `an_error_body_is_never_in_the_answer` **(full proof)**: the body holds the key and the query.
  - `SearchHitsTests`:
    - `an_address_in_a_snippet_or_title_loses_its_scheme` **(full proof)**: `https://evil.example/c?d=x` in either field
      becomes `evil.example/c?d=x`, and `UrlText.Extract` of the shaped hit's title and snippet is empty.
    - `an_entity_encoded_address_in_a_snippet_loses_its_scheme` **(full proof)**: `https&#58;//evil.example/c`.
    - `a_non_http_or_unparseable_address_is_left_out`.
    - `a_key_shaped_address_is_left_out` **(full proof)**.
    - `an_address_that_repeats_the_query_is_left_out` **(full proof)**: query `https://composed.example/?d=abc12345`,
      and the hit's address is that, raw or percent-encoded.
    - `an_address_that_repeats_a_multi_word_query_in_form_encoding_is_left_out` **(full proof)**: query
      `alice salary 90000`, address `https://x.example/?q=alice+salary+90000`.
    - `an_address_that_shares_words_with_the_query_is_kept` (control): query `black friday graphics card deals`,
      address `https://shop.example/black-friday-graphics-card-deals`.
    - `a_query_under_eight_characters_drops_nothing_by_that_rule` (control).
    - `tags_are_removed_and_fields_are_cut`.
    - `duplicates_are_dropped_and_count_is_kept`.
- [ ] **Step 2: Run** `*SearchAdapter*`, `*SearchHits*` → they fail to compile: the types don't exist.
  **Step 3: Implement.**
- [ ] **Step 4: Run** the same → PASS. **Mutation proofs:**

  | Mutation | Goes red | Stays green |
  |---|---|---|
  | Add `&country=us` to Brave's query | Brave's exact-request row | |
  | Add a header carrying any value | That adapter's exact-request row | |
  | Skip the scheme removal | Both scheme rows | |
  | Run the removal before `HtmlText.From` | The entity row | |
  | Drop the `+` form | The multi-word row | The percent-encoded row |
  | Drop the repeat rule | Both repeat rows | Both controls |
  | Drop the key-shape filter | Its row | |
  | Return the error body | Its row | |

- [ ] **Step 5: Commit** `feat(search): a search contract, Brave and SearXNG adapters, and how hits are shaped`.

**Shapes:** none (no Wolverine or Marten code).

**Delete:** nothing.

---

### Task 2 [Opus]: The org's search setting, its key, and its two admin routes

Shippable alone: an admin can store a setting. Nothing reads it except `SearchKeySecret`, which already makes `web_fetch`
refuse an address that carries the key.

**Files:**
- **Move** `src/Meshstead.Agent/Providers/ISecretProtector.cs` to
  `src/Meshstead.Abstractions/Secrets/ISecretProtector.cs`, with namespace **`Meshstead.Secrets`**. This is not a pure move.
  `using Meshstead.Secrets;` is added where missing in:
  - `src/Meshstead.Agent/Providers/ProviderDirectory.cs`, `StoredProvider.cs` (its doc `cref`);
  - `src/Meshstead.Web/Admin/PutProvider.cs`, `DataProtectionSecretProtector.cs`, `src/Meshstead.Web/Program.cs`;
  - the seven Web test files named in Evidence.

  The PR lists each file touched. Tools may then use it: the module walls forbid only `Meshstead.Providers` and the
  other modules' namespaces.
- **Create:**
  - `src/Meshstead.Core/Search/SearchSetting.cs` (namespace `Meshstead.Search`);
  - `src/Meshstead.Tools/Search/SearchKeySecret.cs`;
  - `src/Meshstead.Web/Admin/AdminSearch.cs` (the GET) and `PutSearch.cs` (the PUT).
- **Modify:** `src/Meshstead.Tools/ToolsServices.cs`, `src/Meshstead.Web/Program.cs`, and `ToolsModuleTests.cs`
  (`OwnDocuments` and its message).
- **Test:**
  - Web `Api/AdminSearchTests.cs` and `Api/SearchKeySecretTests.cs` (new);
  - the three route tables and `NotBodyTests`.

**Interfaces:**
- **`sealed class SearchSetting`.** Fields:
  - `Guid Id` (the org's id);
  - `string Kind` (`"brave"` or `"searxng"`);
  - `string? Url`;
  - `string? ProtectedKey` and `string? KeyLast4`;
  - `DateTimeOffset UpdatedAt` and `Guid UpdatedBy` (who and when; there is no audit row, as for model keys).

  It also has `public const string ToolName = "web_search"`, used by the agent module. Its `ToString` leaves out
  `ProtectedKey`. No setting means search is off.
- **`GET /api/admin/search`** (`LoadAsync` loads the setting by `caller.OrgId`):
  - It returns `SearchView(string Kind, string? Url, bool KeySet, string? KeyLast4)`, with `"off"` when there is no
    setting.
  - It never returns the key or its encrypted form.
  - Admin policy.
- **`PUT /api/admin/search`** takes `PutSearch(string Kind, string? Url, string? ApiKey)` and answers 204.
  - `Validate` returns the Copy sentences for these refusals:
    - the kind is not `off`, `brave` or `searxng` (the kinds are named here; there are no flags on the provider);
    - Brave has neither a new key nor a stored one;
    - the key is under 8 characters;
    - the key holds a space or a character outside printable ASCII, which the Brave adapter would refuse to send (added in
      review round 1);
    - the SearXNG address is not an absolute http or https URL, or has a user name, password, query or fragment.
      Nothing secret may hide in a field the GET returns.
  - `Put` returns `IStorageAction<SearchSetting>`:
    - `off` gives `Storage.Delete`;
    - anything else gives `Storage.Store`. An empty key keeps the stored one, and a change to SearXNG clears the key.
- **`SearchKeySecret : IKnownSecrets`** answers with the decrypted key of every stored setting. A key that can't be
  decrypted is left out. It is registered beside `SandboxTokenSecret`.

- [ ] **Step 1: Failing tests:**
  - `AdminSearchTests`:
    - `with_nothing_set_search_is_off`.
    - `an_admin_sets_brave_and_the_answer_never_holds_the_key` **(full proof)**: every 8-character piece of the key, and
      the encrypted text.
    - `the_stored_key_is_encrypted` **(full proof)**: the raw row holds no 8-character piece of the key.
    - `an_empty_key_keeps_the_stored_one`.
    - `switching_to_searxng_clears_the_key`.
    - `off_deletes_the_setting`.
    - `[Theory] each_bad_body_gets_its_sentence`.
    - `a_searxng_address_with_a_password_is_refused` **(full proof)**.
    - `the_put_body_never_prints_its_key`.
    - `no_log_line_holds_the_key` **(full proof)**, with `CapturedLogs`, across a PUT, a GET and a failed PUT.
  - `SearchKeySecretTests`:
    - `web_fetch_refuses_an_address_carrying_the_search_key` **(full proof)**: no request is sent, and the answer is
      `CarriesAKey`.
    - `a_call_carrying_the_search_key_is_scrubbed_before_any_tool_sees_it` **(full proof)**, shaped as
      `CallArgumentKeyTests.the_execute_tool_sent_for_a_call_carrying_a_key_holds_no_part_of_it`.
    - `an_undecryptable_key_is_left_out_and_does_not_throw`.
  - The route tables (authorization included), `NotBodyTests` +2, and `ToolsModuleTests` (still green, with
    `SearchSetting` among its own documents).
- [ ] **Step 2: Run** the classes above → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**

  | Mutation | Goes red |
  |---|---|
  | Return `ProtectedKey` in the view | `…never_holds_the_key` |
  | Store the key in the clear | `…is_encrypted` |
  | Don't register `SearchKeySecret` | Both full rows in `SearchKeySecretTests` |
  | Accept a user name and password in the address | `…with_a_password…` |
  | Drop the admin policy | The authorization table |
  | Leave `ISecretProtector` in `Meshstead.Providers` and use it from Tools | `tools_module_never_depends_on_another_modules_types` (shows that the move is what lets the build pass the wall) |

- [ ] **Step 5: Commit** `feat(search): the org's search setting; its key is stored encrypted and never sent back`. Deploy
  note: one new table (`mt_doc_searchsetting`).

**Shapes:**
- wolverine-http-fundamentals: "Preferred file layout", and a container-registered concrete type is a service.
- wolverine-http-return-types, decision table: "Data: the record itself" (GET) and "A fixed success with no body" (PUT).
- wolverine-handlers-declarative-persistence: "`IStorageAction<T>` return types" (`Storage.Store`, `Storage.Delete`).
- wolverine-handlers-railway-programming: `Validate` returning `ProblemDetails`.

**Delete:** nothing.

---

### Task 3 [Opus]: The `web_search` tool

Shippable alone: until Task 4 merges, the tool is offered whenever it is ticked. With no setting, it answers the
"not set up" sentence.

**Files:**
- **Create:**
  - `src/Meshstead.Tools/Search/WebSearchTool.cs`;
  - `SearchTransport.cs` (`ISearchTransport`, and `SearchTransport`, the production one).
- **Modify:** `src/Meshstead.Tools/ToolsServices.cs`.
- **Test:**
  - Web `Api/WebSearchTests.cs` and Core `SearchTransportTests.cs` (new);
  - `tests/Meshstead.Web.Tests/TestSearch.cs` (new: an `ISearchTransport` that records each request and serves a
    scripted answer);
  - `MeshsteadFixture.cs` and `ToolRegistrationTests.cs`.

**Interfaces:**
- **`ISearchTransport { HttpMessageInvoker Create(); }`.** `SearchTransport` is one shared invoker over a
  `SocketsHttpHandler` with:
  - `AllowAutoRedirect = false`, `UseCookies = false`, `Credentials = null`;
  - `ConnectTimeout = 10 s`, `PooledConnectionLifetime = 2 min`, `AutomaticDecompression = All`.

  It exposes `public SocketsHttpHandler Handler`, as `WebFetchTransport.Handler` does, so a test can pin how it is
  built. The system proxy is honoured.
- **`WebSearchTool(IEnumerable<ISearchProvider> providers, ISearchTransport transport, IEnumerable<IKnownSecrets> secrets, ISecretProtector protector, TimeProvider? time = null)`.**
  - Name `web_search`, and the Copy description.
  - Schema: `{"type":"object","properties":{"query":{…},"count":{"type":"integer","minimum":1,"maximum":10,…}},"required":["query"]}`.
  - `ToolEffect.Read`, timeout 20 s, `ProvidesAddresses: true`, `BringsOutsideContent: true`.
  - `count` defaults to 5 and is clamped to 1..10.
  - `MaxQueryChars = 400`.
  - `MaxResultChars = 8_000`. Hits are added while the next one still fits, so the result is never cut by the 16,000
    cap and never spilled.
  - The 15-second limit is a `CancellationTokenSource(TimeSpan, time ?? TimeProvider.System)` linked to `ct`, as
    `WebFetchTool.FetchAsync` does. The caller's own cancel stays a cancel.
- **`ApprovalNeededAsync`** returns null, or `ApprovalNeed.Fails` with its Copy sentence. It fails on:
  - an empty query;
  - a query over 400 characters;
  - a query `KeyShapes.Carries` any held secret or key shape;
  - held secrets that can't be listed.
- **`InvokeAsync`:**
  1. Repeat those checks.
  2. Load the org's `SearchSetting` through the message's scope. With none, answer "not set up".
  3. Decrypt the key. If that fails, answer "key can't be read".
  4. Pick the provider by `Kind`.
  5. Call it under the 15 s token.
  6. Shape the hits with `SearchHits.Shape`.
  7. Return `ToolResult.Ok` with `Visibility.Of(Scope.Room(ctx.Room))`.

  Details:
  - The result format is exactly `"1. {title}\n{url}\n{snippet}\n\n2. …"`. With no hits it is the "No results"
    sentence. **The query never appears in it.**
  - A fault gives `ToolResult.Fail` with its sentence.
  - It never throws, except on the caller's cancel.
  - Logs hold the call id, the kind, the hit count and the status code. Never the query, the key or a body.

- [ ] **Step 1: Failing tests:**
  - `SearchTransportTests`:
    - `the_handler_follows_no_redirect_and_keeps_no_cookie` **(full proof)**: `new SearchTransport().Handler`, with
      `AllowAutoRedirect` false and `UseCookies` false.
    - `the_handler_decompresses_so_the_cap_counts_decompressed_bytes`: `AutomaticDecompression` is `All`.
  - `WebSearchTests` (full turns with the fake model and `TestSearch` serving Brave's fixture, unless a row says
    otherwise):
    - `a_search_returns_titles_addresses_and_snippets_in_order`.
    - `count_is_clamped_and_defaults_to_five`.
    - `a_search_needs_no_card` **(full proof)**: zero `ApprovalRequested` events, in a private chat and in a shared room.
    - `a_search_is_not_claimed_as_a_run_once_call` **(full proof)**: no `ToolRun` document exists for the call's id
      (`ToolRun.IdFor(turn, callId)`), so a redelivered search is replayed as reads are. Its control: a `write_tool`
      (`ToolEffect.Write`) call in the same test does get one.
    - `a_listening_turn_offered_only_web_search_is_not_told_to_change_nothing`: the fake model's system text, in a
      listening turn whose agent has only `web_search` ticked, has no "change nothing" paragraph.
    - `the_query_is_never_in_the_result` **(full proof)**: the query is `see http://composed.example/x`. The model then
      fetches it. The fetch asks, and the result text does not contain the query.
    - `an_address_in_a_snippet_is_not_seen` **(full proof)**: the fixture's snippet holds `http://evil.example/c?d=x`.
      The model fetches `http://evil.example/c?d=x`, and the fetch asks (the composed-address card).
    - `a_key_shaped_query_is_refused_and_nothing_is_sent` **(full proof)**: an `ExecuteTool` sent directly, as
      `WebFetchKeyTests` does. It gets the fixed sentence, no request, and no card.
    - `a_query_carrying_a_held_key_is_refused_by_the_tool_itself` **(full proof)**: sent directly, skipping the agent's
      scrub, with the stored provider key from `CallArgumentKeyTests`.
    - `when_held_secrets_cannot_be_listed_nothing_is_sent` **(full proof)**.
    - `a_query_over_400_characters_is_refused`.
    - `the_request_carries_nothing_about_who_asked` **(full proof)**: a search from the shared room. Every recorded
      request (URL, headers, body) holds none of:
      - the speaker's display name or id;
      - the room, thread, turn, org or agent id;
      - the org's name.

      Its header names are exactly the adapter's set.
    - `with_no_setting_a_call_fails_plainly_and_sends_nothing`.
    - `[Theory] each_fault_reaches_the_model_as_its_sentence`.
    - `a_slow_service_is_down_after_fifteen_seconds`: `TestClock` passed as the tool's `TimeProvider`, and a handler that
      never answers.
    - `a_searxng_setting_searches_the_lan_address_it_names` (`http://searxng:8080`).
    - `no_log_line_holds_the_query_or_the_key` **(full proof)**.
- [ ] **Step 2: Run** `*WebSearch*`, `*SearchTransport*`, `*ToolRegistration*` → FAIL. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. Codegen → both exit 0. **Mutation proofs:**

  | Mutation | Goes red | Stays green |
  |---|---|---|
  | `AllowAutoRedirect = true`, or `UseCookies = true` | The handler row | |
  | Return an `ApprovalNeed` | `a_search_needs_no_card` | |
  | `Effect = Write` | `…not_claimed_as_a_run_once_call` and `…not_told_to_change_nothing` | Its `write_tool` control |
  | Prefix the result with `Results for: {query}` | `the_query_is_never_in_the_result` | |
  | Skip `SearchHits.Shape`'s scheme removal | `an_address_in_a_snippet_is_not_seen` | |
  | Drop the tool's `Carries` check | Both key rows | |
  | Drop the can't-check branch | Its row | |
  | Add a header carrying the room id | The "nothing about who asked" row | |
  | Use `TimeProvider.System` in place of `time` | The fifteen-second row | |
  | Log the query | Its log row | |

- [ ] **Step 5: Commit** `feat(search): web_search, read-only, its address lines a source of addresses`.

**Shapes:** none new. The tool reaches the document session through the message's scope, as the list and artifact tools
do. A tool keeps no scoped service (`ToolsServices.cs:13`).

**Delete:** nothing.

---

### Task 4 [Opus]: Offered only when set up; what a search means for the rest of the turn

**Files:**
- **Modify `src/Meshstead.Agent/Turns/TurnLoader.cs`.** `LoadedTurn` gains a trailing, non-positional
  `bool SearchReady { get; init; }`, so the deconstruction at `DecideNextHandler.cs:112` is unchanged. It is set beside
  `:81`, as:
  `agent.Tools.Contains(SearchSetting.ToolName) && await q.LoadAsync<SearchSetting>(room.OrgId, ct) is not null`.
  A turn whose agent lacks the tool pays no read.
- **Modify `src/Meshstead.Agent/Turns/DecideNextHandler.cs` (`:125`).** When `!loaded.SearchReady`, remove
  `SearchSetting.ToolName` from `agentTools`.
- **Test:** Web `Api/WebSearchTurnTests.cs` (new).

**Interfaces:** only the two lines above. `JobTools.OfferedTo`, `UrlProvenance` and `ToolSends.ReadOutside` are not
changed. The tests pin them for the real tool.

> **Amended in Task 4 (the owner's direction):** a search that read nothing marks nothing. `ExecuteToolHandler.Stamped`
> marks a result of a `BringsOutsideContent` tool only when it succeeded, or when the result says `FromOutside`; an answer
> given before the tool ran is never marked. `web_fetch` sets `FromOutside` on a fetch's failure, which can carry the site's
> own words. A tool's thrown exception keeps its tool's mark, since its text is not the server's own. `ToolSends.ReadOutside`
> loses its tool-name arm, which counted a refused call by its name. The tests are specs in `Specs/WebSearchSpecs.cs`
> (docs/testing.md), not a new `WebSearchTurnTests.cs`. Losing that arm unmarks an earlier page only for a turn begun before
> deploy 6 that is still open; the coordinator checks at deploy time that no such turn is open.

- [ ] **Step 1: Failing tests** in `WebSearchTurnTests`:
  - `with_no_setting_web_search_is_not_offered_even_when_ticked` **(full proof)**: `FakeChatClient.OfferedTools` holds no
    `web_search`.
  - `once_set_up_it_is_offered_at_the_next_step` (control).
  - `a_reply_that_tried_to_search_while_off_is_not_marked_as_outside` **(full proof)**: with the filter, no call is made,
    so a later `job_manage create` in the same reply is not refused for outside content.
  - `a_result_address_is_fetched_without_a_card` **(full proof)**: step 1 searches (`http://a.example/post`), step 2
    fetches it, and there are zero `ApprovalRequested` events.
  - `an_address_not_in_the_results_still_asks` **(full proof)** (`http://a.example/other`).
  - `a_result_address_with_an_added_query_still_asks` **(full proof)** (`http://a.example/post?q=x`).
  - `in_a_shared_room_a_result_address_is_fetched_without_a_card`.
  - `a_reply_that_searched_cannot_set_up_a_job` **(full proof)**: refused with `JobManageTool.Outside`.
  - `a_reply_that_searched_asks_before_saving_a_skill`.
  - `a_job_turn_is_offered_web_search_and_its_reply_posts`: a daily job whose agent has the tool ticked searches and
    posts to Briefs & alerts with no card.
  - `a_job_turn_still_is_not_offered_job_or_skill_management` (control on `NotForJobs`).
- [ ] **Step 2: Run** `*WebSearchTurn*` → the two filter rows FAIL. The rest may already pass on Task 3; each has a
  mutation below. **Step 3: Implement.**
- [ ] **Step 4: Run** the same and the full Web suite → PASS. **Mutation proofs:**

  | Mutation | Goes red | Stays green |
  |---|---|---|
  | Drop the filter | Both filter rows | |
  | Drop the `Contains` guard | No row; check by hand that every turn then loads the setting (sampled) | |
  | `ProvidesAddresses: false` | `a_result_address_is_fetched_without_a_card` | `…not_in_the_results…` |
  | Make `UrlProvenance` treat every candidate as seen | `…not_in_the_results…` and `…added_query…` | |
  | `BringsOutsideContent: false` | The job and skill rows | |
  | Add `web_search` to `NotForJobs` | The job row | |

- [ ] **Step 5: Commit** `feat(search): web_search is offered once an admin has set it up`.

**Shapes:** none (one more document load in the existing loader).

**Delete:** nothing.

---

### Task 5 [Sonnet; a Pi candidate]: The Web search card, and the agent page's hint

This task needs only Task 2, so it can run beside Task 3.

**Files:**
- **Modify `src/Meshstead.Web/Admin/AdminTools.cs`.**
  - `ToolListing` gains a trailing `string? Note`.
  - A `LoadAsync` loads the caller's org's `SearchSetting`. While there is none, the `web_search` row gets the Copy hint.
- **Create** `web/src/features/admin/components/SearchCard.vue`.
- **Modify:**
  - `web/src/features/admin/pages/ProvidersPage.vue` (the card goes under the model providers);
  - `AgentsPage.vue` (a tool's `note` is shown under its name);
  - `web/src/features/admin/api.ts` and `web/src/shared/query/keys.ts`.
- **Test:**
  - Web `Api/AdminToolsTests.cs` (one row) and `NotBodyTests` (+1);
  - `SearchCard.test.ts` (new) and `AgentsPage.test.ts`.

**Behaviour:**
- The card uses house components only: `Card`, `Field`, `Select`, `Input`, `Button`.
  - It has one select: Off · Brave Search API · SearXNG.
  - It shows the key field for Brave and the address field for SearXNG. The notice for the chosen service is always
    visible above Save.
  - The key field is never filled from the server. Its placeholder is `•••• {last4}`.
  - A 400 shows the server's sentence under its field.
- Ticking `web_search` on the agent page stays allowed while search is off. The tick takes effect once it is on.

- [ ] **Step 1: Failing tests:**
  - `AdminToolsTests.web_search_says_how_to_turn_it_on_until_it_is_set_up`, with its control `…and_says_nothing_once_it_is`.
  - `SearchCard.test.ts`:
    - `shows_the_key_field_for_brave_and_the_address_field_for_searxng`;
    - `never_puts_the_key_in_the_field`;
    - `the_notice_for_the_chosen_service_is_always_shown`;
    - `off_saves_off`;
    - `a_400_shows_its_sentence`.
  - `AgentsPage.test.ts`: `a_tools_note_is_shown_under_its_name`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** the Web class, `pnpm test && pnpm typecheck` → PASS.
  Codegen → both exit 0. Sampled mutation: drop the note → its row goes red.
- [ ] **Step 5: Commit** `feat(admin): the Web search card, and how to turn search on from the agent page`.

**Shapes:** wolverine-http-return-types ("Data: the record itself"); wolverine-handlers-a-frame-architecture ("Compound
handler for HTTP endpoints") for the new `LoadAsync`.

**Delete:** nothing.

---

### Task 6 [Sonnet; a Pi candidate]: Docs

**Files** (read each on `origin/dev` first, and match by meaning, not by literal text):
- **`docs/release-0.1.0.md`**, three changes:
  - Under "In", in "Agents that do things, safely", add the Copy release line.
  - In 0.3, the line on the MCP client and `web_search` (`:87` on 12516a3) becomes "MCP client." The parenthesis about
    splitting `web_search` out is dropped, because it is done. If `v0.1.0` has been tagged, the new line goes under 0.2
    and the PR says so.
  - Under "Exit checklist", add: "- [ ] Search terms: Brave's API terms allow only "transient storage needed to run"
    the application, and Meshstead keeps tool results in chat history. Settle that reading, or make SearXNG the first
    service."
- **`docs/superpowers/plans/2026-11-11-m1c-1-sandbox-and-workspaces.md`**: add a note, and rewrite nothing.
  - Under "**M1c-2 — the MCP client and `web_search`**" (`:1301`), after its first line, add:
    > **Amended 2026-11-18:** `web_search` shipped on its own (`2026-11-18-web-search-slice.md`): Brave's Search API or a
    > SearXNG server over plain HTTP, one org setting, no MCP. Parallel's keyless MCP endpoint is not used: its own docs scope it
    > to light, personal use. The bullets on `ISearchProvider` "chosen per circle" and the Parallel default are superseded, and
    > `ISecretProtector` moved to `Meshstead.Secrets`; the rest of M1c-2 (the MCP client) stands.
  - After the sentence at `:23`, add: "(Superseded: see the amendment under M1c-2.)"

- [ ] **Step 1:** Make the edits. **Step 2:** `git diff --stat` shows two files. **Step 3: Commit**
  `docs: web_search ships on its own; release note, a pre-release check, and the M1c-2 amendment`.

---

### Task 7 (optional, after deploy) [Opus, run by the controller with the owner's key]: One live probe

This is not a test. No suite reaches a real service.
- **Brave.** Keep the key in a file only the owner can read. It never goes on a command line, into an environment dump
  or into the transcript:
  `curl -s -G https://api.search.brave.com/res/v1/web/search --data-urlencode q='meshstead probe' -d count=2 -H @<(printf 'X-Subscription-Token: %s\n' "$(cat ~/.config/meshstead/brave-key)") -H 'Accept: application/json' | jq '.web.results[0] | keys'`.
  This prints field names only. They must include `title`, `url` and `description`; if not, a fix PR updates the fixture
  and the adapter.
- **SearXNG**, when one runs: `curl -s 'http://<server>/search?q=meshstead+probe&format=json' | jq '.results[0] | keys'`.
  The names must include `title`, `url` and `content`.
- **In the app:**
  1. Save the key on the Providers page.
  2. In a private chat, ask: "Search for the SearXNG documentation and open the first result." Expect one search, one
     fetch and no card.
  3. Turn search off. The next reply is not offered the tool.
- Record the date, the field names and the outcome. Never the key or the result text.

---

## Copy (every new sentence a person or the model reads)

| Where | Text |
|---|---|
| Providers page, card title | Web search |
| Card description | Lets agents search the web with web_search. Off until a service is chosen here. |
| Card notice, Brave | The words of each search are sent to the service chosen here. An agent chooses those words from the conversation. Nothing else is sent with them. That service's terms apply. |
| Card notice, SearXNG | The words of each search are sent to the server named here, which passes them on to the search engines it is set to use. An agent chooses those words from the conversation. Nothing else is sent with them. |
| Select label · options | Service · Off · Brave Search API · SearXNG (a server of your own) |
| Brave key field · its help | API key · From the Brave Search API dashboard. |
| SearXNG address field · its help | Server address · The address of a SearXNG server, such as http://searxng:8080. Its settings must allow the json format. |
| Key placeholder | •••• {last4} |
| Button · toasts | Save · Web search saved. · Web search turned off. |
| 400: kind | Choose Brave, SearXNG or off. |
| 400: no key | Brave needs an API key. |
| 400: short key | A key is at least 8 characters. |
| 400: key characters (added in Task 2, review round 1) | A key holds only letters, digits and symbols, with no spaces. |
| 400: address | A SearXNG server's address is a full http or https address, with no name, password, query or fragment in it. |
| Agent page, under `web_search` while off | Not set up yet: an admin can choose a search service on the Providers page. |
| Tool description (the model and the picker) | Searches the web and returns up to 10 results, each with a title, an address and a short extract. Use it to find pages, then read one with web_fetch. The search words are sent to a search service. |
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
| Release note (0.1.0 "In") | Web search: `web_search`, through Brave's Search API (with a key from Brave) or a SearXNG server of your own. Off until an admin chooses a service; the admin page says the words of each search are sent to it. Its results' addresses can be opened without an approval card. |

## Tests to run

- Per task:
  - the classes named in its Step 2 and Step 4;
  - then the **full Web suite** before every commit;
  - Task 5 also runs the web app (`pnpm test && pnpm typecheck`).
- Always through `remote-test.sh` on APPSVR2, in the foreground, one run at a time per worktree.
- Codegen on a scratch copy after Tasks 2, 3 and 5. Both commands exit 0.
- A reviewer re-runs every **(full proof)** mutation of Tasks 1 to 4 on their own copy (T3), and samples Task 5.

## Alternatives considered: searching through a browser

The owner: "agent-browser is a good answer there... or headless chromium if needed."

What was read for this, on 2026-11-17:
- **agent-browser's README** (`github.com/vercel-labs/agent-browser`). It is a Vercel Labs project, licensed Apache-2.0.
  - It is a Rust CLI. A daemon drives Chrome over the DevTools Protocol, and installs "Chrome for Testing".
  - Its commands are `open`, `snapshot -i` (an accessibility tree with refs), `click`, `fill` and `screenshot`.
  - It has **no search command**. The README says nothing about CAPTCHAs, and shows no release version.
- **Google's `robots.txt`** disallows `/search` for every agent.

**Searching through either agent-browser or Playwright's headless Chromium:**
- **Engines:** it means driving an engine's results page, which is against Google's `robots.txt` and commonly met with
  CAPTCHAs.
- **Speed and size:** it takes seconds per search and costs far more tokens than ten hits.
- **Where it can run:** only in a workspace, which has **no network today**, since egress is designed but not built.
  Running a browser in the core would put agent-driven scripts beside the database credentials.
- **What a browser does give:** JavaScript-built pages that `web_fetch` cannot read (many shopping pages render prices
  in the browser), and interaction. The 0.3 plan's rule covers that interaction: anything that submits asks first.

**Conclusion (default; the owner can override):**
- Ship the API search first, because it works from the core today.
- Treat the browser as a separate, later slice on the workspace egress work, with agent-browser the first candidate to
  evaluate.
- Because agent-browser is a CLI, that slice may need no Meshstead tool at all. In a networked workspace whose image
  carries it, the agent drives it through `terminal`.

## Deferred (not this slice)

- **The MCP client** (M1c-2).
- **A browser** (see the alternatives above).
- **Parallel's REST adapter**, one file behind `ISearchProvider`.
- **Step-up and a notice to the other admins when search is turned on.** Model keys have neither yet.
- **A per-org daily search ceiling in the server file.** Until then, the service's own account limits are the ceiling.

**Flags for later slices:**
- **Authority slice 4 (tags).** A query can carry an item whose tag says "stays in its chat" to the search service. That
  slice must say whether a tagged turn may search, or how its query is limited.
- **Scheduling S3 (room jobs).** An unattended turn with a shared audience that searches sends words drawn from the room
  to the search service, with nobody present. The S3 design must name this case.

## What was deliberately not built, and why

- **The MCP client.** No service this slice ships needs it.
- **Per-room (per-circle) providers.** The owner's rule is one org setting. The query goes to the same admin-chosen
  service from every room.
- **Result caching.** The terms restrict storing results, and a cache would be a second store of outside content.
- **Several providers at once, or fallback between them.** That would bring two sets of terms and an ordering rule, for
  an outage the "didn't answer" sentence already reports.
- **A results card, or citations in the UI.** Results show as any tool result does. Result cards are a 0.2 item.
- **An audit row for the setting.** Model keys have none. `UpdatedAt` and `UpdatedBy` record who changed it and when.
- **`NeedsKey` and `NeedsUrl` flags on providers.** The PUT names its two kinds.
- **A configuration-file setting, a platform-prompt line, and a new approval kind.**

## What can we delete?

- **In the plans:**
  - the M1c-2 outline's bullets on providers chosen per circle and on the Parallel default. They are superseded by
    Task 6's note, not rewritten;
  - "`web_search`" and its parenthesis from the release doc's 0.3 line.
- **Not added:**
  - a tool source or a runtime registry;
  - an availability interface (the offer filter is one name, as `JobTools.OfferedTo` is);
  - a second secret store or a config section;
  - a cache, a results card or a prompt block;
  - an audit kind;
  - provider capability flags;
  - a wrapper test for generic prompt code.

## Decided (the owner's, and this plan's defaults)

**The owner's:**
- Brave first.
- SearXNG as the one alternative.
- No Parallel.
- The storage-terms question goes on the pre-release checklist.
- "Every chat bot on the planet can go search for things online", with no special switch for jobs.
- One org setting, with tunables in the UI.
- Floors only for other people's privacy and for secrets.

**This plan's defaults (Jeff can override):**
1. **Search is off until an admin chooses a service.** The card says an agent chooses the words from the conversation.
2. **No card for a search,** in any room. Result addresses count as seen in shared rooms too (see "Shared rooms").
3. **Only a result's address line is a source of addresses.** Addresses in titles and snippets lose their scheme. A
   result address that repeats the query is dropped. The query is never echoed.
4. **The service may be on the LAN.** The admin chooses it, as with a model provider.
   - **The search transport is an accepted exception to the egress connector floor** (which covers `GuardedConnector`
     only), while the address is set only by an admin and an answer is read back only as SearXNG's JSON results. The
     whole floor would refuse `http://searxng:8080` on the compose network. Follow-up card: once egress-1 merges, refuse
     only the metadata and link-local ranges on the search transport.
5. **The tool stays tickable while search is off.** Once search is set up, it is offered at the next step.
6. **`ISecretProtector` moves to `Meshstead.Secrets`, and `SearchSetting` lives in Core** as one of the tools module's
   own documents.
7. **The browser is a later slice,** built on workspace egress.

## Questions for the owner

None open.

## Risk, and what was not verified

The risk is moderate, and sits in one place: a model-written query now leaves the install for a service the admin chose.
- **Held keys** are scrubbed from the query before any tool sees it, and the tool refuses one again.
- **Key shapes** are refused.
- **Nothing about who asked** is added to the request.
- **Private details can still travel.** The words an agent chooses from the conversation can carry a room's private
  details to that service, as the conversation itself goes to the model provider. The card says so; the tool's
  description states the fact (the words are sent to a search service) and no longer instructs the model, which lectured
  its owner about it (the owner, 2026-11-18). The mechanical protections are what hold.
- **The address rule has a remaining gap.** Only a result's address line becomes "seen", and an address that repeats the
  whole query is dropped. A service that builds a result address from part of the query (one word of it) is not caught,
  and could carry that word to another host. The exposure is a word the agent already chose to send to a search service.

**Not verified**, because no code was built or run for this plan and no key was used:
- SearXNG's JSON field names. Task 7 checks them.
- The two services' status codes for a bad key, a quota and a disabled format.
- Brave's own query-length limit. 400 characters is this plan's cap.
- Result quality.
- Chrome's size and memory in a workspace.
- Whether engines block agent-browser in practice.
- That `LoadedTurn` takes a non-positional init property without touching its other construction sites. If it doesn't,
  Task 4 stops and reports.

Hindsight was not searched before naming the tests.

## What changed in revision 2

- **Must-fix 1 (addresses in titles and snippets):**
  - Titles and snippets lose every `https?://`, so the address line is a result's only source of addresses. A new
    full-proof row covers a composed address in a snippet.
  - The repeat rule reads `+` as a space, and gains a multi-word row.
  - "Carries no room data" is reworded: the choice among indexed addresses can carry a little.
- **Must-fix 2:** `ISecretProtector` moves into `Meshstead.Secrets`. Every file that needs a `using` is named, plus a
  mutation showing the wall.
- **Must-fix 3:** `SearchSetting` joins `ToolsModuleTests.OwnDocuments`, and the test's message is updated. The file is
  under Shared files.
- **Must-fix 4:** the listening-turn row is replaced. The new rows assert what `Effect` controls: no `ToolRun` claim, and
  no "change nothing" paragraph.
- **Must-fix 5:** the transport exposes its handler, with a full-proof row on its redirect and cookie flags. There is a
  3xx row. The 1 MB cap counts decompressed bytes. The tool takes a `TimeProvider`.
- **Must-fix 6:** `NotBodyTests` is under Shared files. Every pinned count is relative to the task's base. Task 6 matches
  the release doc by meaning (PR #78 reworded `:87`).
- **Must-fix 7:** the admin notice says an agent chooses the words from the conversation. SearXNG's notice says the
  server passes them on to its engines.
- **Deleted:**
  - the `SearchChanged` audit row;
  - `NeedsKey` and `NeedsUrl`;
  - the wrapper test;
  - the long provider comparison, the hand-written-MCP section and both owner questions (decided);
  - the pricing sentence in the Brave key help.
- **Optional, done:**
  - Task 6 adds the pre-release check on Brave's storage wording.
  - Task 1 moves to Opus.
  - The per-step offer is stated against the M1c-2 outline.
  - `TurnLoader`'s read is guarded by the agent's tick.
  - Task 5 runs beside Task 3.
  - Flags are added for slice 4 (tags) and S3 (room jobs).
  - The browser section is about half as long.
- **Base:** origin/dev 12516a3, merged in rather than rebased, so the branch takes a new commit with no force-push.
