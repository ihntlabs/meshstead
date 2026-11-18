# Meshstead: rich agent output (design note)

Date: 2026-11-12. Owner: Jeff Johnson. Targets release 0.2 (`docs/release-0.1.0.md`, "Later"): bundled
skills (weather first), result cards, shared files and images, and the persisted step log. Evidence is in
the research report (`reports/Agent output presentation practices.md`, "the report" below) and its five
note files; this note cites them and does not repeat them. Nothing here was decided by Jeff yet: every
decision is *Fable's call* unless it quotes the release plan. The ones most worth a second look are in
"Still open".

## Principle

Whatever the model writes is data. Meshstead never acts on a string the model chose: not a path, not a
URL, not markup. Every rich output goes through one channel: a typed part, checked on the server, stored
as an event with its own visibility. The report's conclusion is the reason: each rich feature that failed
elsewhere acted on a model-chosen string, and each fix that held replaced the string with a typed event.

## What exists today

- A turn's events sit on the thread's stream: `TurnStepDecided` (text and calls), `ToolCallCompleted`
  (content and its visibility), `ApprovalRequested`, `ApprovalDecided`, `TurnStepRetried`, `TurnParked`,
  `TurnResumed`. `TurnStepRecord` projects them inline. So narration, calls and results are already
  stored.
- `ToolResult` is an outcome, a text and a `Visibility`. `ExecuteToolHandler` cuts the text and answers
  with `ToolExecuted`.
- The hub sends `turnStarted`, `turnDelta`, `toolStarted`, `toolFinished`, `approvalRequested`,
  `turnCompleted`, each worked out per connection.
- The client keeps a `Typing` bubble per turn. `onApprovalRequested` removes it, and `onTurnReset` empties
  its narration. Nothing of a turn's work is shown after it ends.
- `renderMarkdown` is markdown-it with `html: false`, then DOMPurify's `html` profile.
- There is no artifact store, no CSP, no Trusted Types, and `Person` has a time zone but no place.

Tonight's two fixes stay as the base: `61b09b0` (a remote image is a card until tapped) and `1faaf1c`
(narration between tool calls stays on the bubble). Section 6 tightens the first; section 5 replaces the
second with a stored list.

## 1. The one channel: turn parts

**A turn is an ordered list of parts.** A part is one thing a reader sees: a line of narration, a tool
call, an approval, a file, a card, a chart. Parts are never removed or reordered. A part's status may
only move forward (running, then done).

**Most parts are derived, not new events.** A new inline projection, `TurnPartsRecord` (one document per
turn), reads the events that already exist:

| Part kind | Comes from |
|---|---|
| `narration` | `TurnStepDecided.Text` on a step that has calls |
| `tool_call` | each `RequestedCall`; done on `ToolCallCompleted` |
| `approval` | `ApprovalRequested`; decided on `ApprovalDecided` |
| `retry` | `TurnStepRetried` |
| `file`, `card`, `chart`, `reasoning` | the new event, below |

The existing events stay the loop's source of truth. Nothing is stored twice, and threads written before
this note get a step log when the projection is built. The document holds no tool output: a `tool_call`
part carries the call id, and the output is read through `IConversationReader`, which already withholds
what a reader may not see.

**One new event** carries everything that is not derivable:

```csharp
public sealed record TurnPartAdded(
    Guid TurnId, int Step, string PartId,
    string Kind, int KindVersion,      // "card" 1, "file" 1, "chart" 1, "reasoning" 1
    string? CallId,                    // the tool call that produced it, if any
    string Summary,                    // plain text, made by the server, at most 500 characters
    string DataJson,                   // the payload, checked against the kind's schema
    string Scope, List<string> Tags, List<Guid> SharedWith, bool GuestVisible,
    DateTimeOffset At) : ITurnStepEvent;
```

It is appended in the same transaction as the `ToolCallCompleted` of the call that produced it, straight
after it. Order in the list is stream order.

**How a tool emits one.** `ToolResult` gains `IReadOnlyList<ToolOutput> Outputs` (empty by default).
`ToolOutput` is `CardOutput`, `FileOutput` or `ChartOutput`. `ExecuteToolHandler` checks each one before
it answers: schema, size, limits, and for files the copy into storage. What survives goes on
`ToolExecuted` as a new optional list; what fails becomes one sentence added to the text the model sees
("The card was not shown: …"). `Content` stays what the model reads. A part's visibility is the
visibility of the result that carried it and can never be wider.

**Versioning under Marten** (`marten-event-versioning-and-upcasting`):
- The stored name `turn_part_added` never changes. If the class is ever renamed, it is mapped with
  `MapEventType<T>("turn_part_added")`.
- `DataJson` is a string, as `ArgumentsJson` is. Marten never binds a payload to a CLR type, so a card's
  schema can change without an upcaster. Payloads are versioned by `Kind` and `KindVersion`. A version,
  once shipped, is never edited; a change is a new version, and the registry keeps every version.
- The envelope changes only by adding nullable properties with defaults, the way `CallsEndBy` was added.
  A breaking change would be `MapEventTypeWithSchemaVersion<TurnPartAddedV2>(2)` with an upcaster
  registered under the explicit stored name. None is planned.
- `ToolExecuted` keeps its identity `meshstead.tool.executed.v1`: the new list is optional, and a message
  in flight without it reads as empty.
- The hub gets one new message, `turnPart {turnId, seq, part}`. A client that does not know a kind or
  version draws its `Summary`.

This does not wait for per-turn streams (also 0.2). `TurnPartAdded` is an `ITurnStepEvent` and moves with
the others.

## 2. Files and images

**`share_file(path, title?)` is the only way a file reaches the chat.** There is no auto-capture and no
directive in prose (the report on Hermes's `MEDIA:` and issue #59044).

- **The declared directory is `outputs/`** at the top of the workspace. `share_file` accepts only a
  regular file under it. The sandbox service gets one new operation, export, which opens the path with no
  symlink followed in any segment and streams the bytes. It refuses directories, links and anything whose
  real path leaves `outputs/`. On a Reach A box the same rule keeps `~/.ssh` out of reach.
- **Publishing copies the bytes** into the artifact store. Resetting or undoing a workspace never breaks
  an old message.
- **The artifact store** is new: `IArtifactStore` in Core. An `Artifact` document holds the id (a random
  128-bit value), thread, room, org, title, size, SHA-256, the sniffed media type, provenance, and the
  visibility. Bytes live on a volume under `artifacts/<thread>/<id>`. The nightly backup adds that
  folder.
- **Visibility** is the workspace's, read with `Workspaces.VisibilityAsync` as every workspace tool does.
  A private workspace's file therefore cannot be published into a shared room.
- **Limits**, all settings: 25 MB a file, 10 files a turn, 500 MB a thread. Over a limit, the call fails
  and says which.
- **Media type comes from the bytes**, never the name. PNG, JPEG, GIF and WebP up to 1 MiB show inline.
  Text, Markdown, CSV and JSON up to 2 MiB get a text preview. Everything else, and everything larger, is
  a row with a name, size and Download. HTML and SVG are download-only in 0.2, with their source shown as
  text. There is no artifact frame yet.
- **Every fetch is checked.** `GET /api/threads/{thread}/artifacts/{id}` needs the session cookie, a
  viewer who is in the room now, and `VisibilityPolicy.CanSee` against the org as it is now. The id is
  not a capability. The response carries `X-Content-Type-Options: nosniff`, `Cache-Control: private,
  no-store`, `Cross-Origin-Resource-Policy: same-origin`, `Content-Security-Policy: sandbox;
  default-src 'none'`, and `Content-Disposition` with the title and the file's extension as `filename*`: `attachment`
  for anything that is not one of the four image types, `inline` for those.
- **An artifact belongs to one thread.** To use it elsewhere the agent shares it again there, which runs
  the visibility rule again.
- **The viewer** is the existing `ImageViewer`, fed the artifact URL. It gains the title, the provenance
  label and Download.
- **Placement.** File, card and chart parts are *result parts*: they stay visible under the turn's
  answer after the step log folds. The model never writes a link to them. `share_file` answers "Shared
  as 'plot.png'. It shows in the chat; don't link it."

**Provenance** is set by the server from which code path made the part, never from an argument:

| Class | Set when | Label |
|---|---|---|
| `rendered_from_data` | a chart part (section 4) | "Rendered from data", linking to rows and code |
| `generated` | a tool registered as an image generator (section 7) | "AI-generated image · model" |
| `supplied` by `workspace` | `share_file` | "From the agent's workspace" |
| `supplied` by `person` or `tool` | an upload; bytes a core tool fetched | "Uploaded by Amanda"; "Fetched by web_fetch" |

A matplotlib PNG is `supplied` by `workspace`. The server does not hold its rows, so it does not claim
they exist.

**On a text-only channel** a file part is its summary ("File: plot.png, 84 KB, from the agent's
workspace"). Where the channel can carry a file, the core uploads the bytes itself. It never sends a URL
that points back at Meshstead.

## 3. Result cards

**The envelope** is the `DataJson` of a `card` part:

```json
{ "type": "weather", "version": 1, "id": "c_7f3a…", "rev": 1,
  "data": { … }, "actions": [ { "actionId": "a1", "kind": "refresh" } ] }
```

- **The server assigns `id` and `rev`.** A tool that wants to update a card returns a `CardOutput` that
  names the earlier id. The server checks it is the same tool in the same thread, then appends a new part
  with the next `rev`. The client draws the latest revision where the first one stood; older ones stay in
  the log. Nothing is edited in place.
- **`Summary` is made by the server**, by code registered with the card type:
  `ICardType { Type; Version; Schema; Summarise(data, units) }`. It is the text fallback, the
  screen-reader label, the notification text and the Telegram rendering. The model never writes it.
- **Validation** is JSON Schema 2020-12 with `additionalProperties: false` and format assertion on, in
  `ExecuteToolHandler`, before anything is stored or sent. A card that fails is not shown.
- **Data carries no markup, colours or URLs.** Strings are drawn as text. Icons come from enums.
- **The client registry** is `web/src/features/chat/cards/registry.ts`: `"weather@1"` maps to a lazily
  loaded component. An unknown type or version draws `SummaryCard`, which is the summary as text. Clients
  do not advertise what they support; the fallback makes that unnecessary in 0.2.
- **Units and locale are the viewer's.** Data is metric. Each client formats for its own person.
- **Actions are references.** The client receives `actionId` and `kind`, never arguments. A click posts
  `POST /api/threads/{thread}/parts/{partId}/actions/{actionId}`. The server loads the stored part, takes
  the tool and arguments from the event, and checks the clicker is in the room now and may see the part.
  It then runs the call as a one-step turn with no model call, with the clicker as speaker. That reuses
  the lease, the visibility rule, the step log and approvals unchanged.
- **Confirmations are the host's.** A dangerous action raises the ordinary `ApprovalCard`, from
  `ApprovalNeededAsync`. No card can draw a confirmation of its own, and labels come from `kind`, so a
  card cannot fake one (the report on fake approval prompts).

### Weather card v1

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "meshstead:card/weather/1",
  "type": "object",
  "additionalProperties": false,
  "required": ["place", "observedAt", "timeZone", "current", "daily", "source"],
  "properties": {
    "place": {
      "type": "object", "additionalProperties": false, "required": ["name"],
      "properties": {
        "name":    { "type": "string", "minLength": 1, "maxLength": 80 },
        "region":  { "type": "string", "maxLength": 80 },
        "country": { "type": "string", "pattern": "^[A-Z]{2}$" }
      }
    },
    "observedAt": { "type": "string", "format": "date-time" },
    "timeZone":   { "type": "string", "pattern": "^[A-Za-z][A-Za-z0-9_+/-]{0,63}$" },
    "current": {
      "type": "object", "additionalProperties": false,
      "required": ["temperatureC", "apparentC", "humidityPct", "windKph", "windFromDeg",
                   "precipitationMm", "condition", "isDay"],
      "properties": {
        "temperatureC":    { "$ref": "#/$defs/tempC" },
        "apparentC":       { "$ref": "#/$defs/tempC" },
        "humidityPct":     { "type": "integer", "minimum": 0, "maximum": 100 },
        "windKph":         { "type": "number", "minimum": 0, "maximum": 500 },
        "windFromDeg":     { "type": "integer", "minimum": 0, "maximum": 360 },
        "precipitationMm": { "type": "number", "minimum": 0, "maximum": 2000 },
        "condition":       { "$ref": "#/$defs/condition" },
        "isDay":           { "type": "boolean" }
      }
    },
    "daily": {
      "type": "array", "minItems": 1, "maxItems": 7,
      "items": {
        "type": "object", "additionalProperties": false,
        "required": ["date", "condition", "highC", "lowC"],
        "properties": {
          "date":      { "type": "string", "format": "date" },
          "condition": { "$ref": "#/$defs/condition" },
          "highC":     { "$ref": "#/$defs/tempC" },
          "lowC":      { "$ref": "#/$defs/tempC" },
          "precipitationChancePct": { "type": "integer", "minimum": 0, "maximum": 100 },
          "sunrise":   { "type": "string", "format": "date-time" },
          "sunset":    { "type": "string", "format": "date-time" }
        }
      }
    },
    "source": { "const": "open-meteo" }
  },
  "$defs": {
    "tempC": { "type": "number", "minimum": -100, "maximum": 70 },
    "condition": { "enum": ["clear", "mostly_clear", "partly_cloudy", "overcast", "fog", "drizzle",
      "freezing_drizzle", "rain_light", "rain", "rain_heavy", "freezing_rain", "snow_light", "snow",
      "snow_heavy", "showers", "showers_heavy", "snow_showers", "thunderstorm", "thunderstorm_hail",
      "unknown"] }
  }
}
```

There are no coordinates in the card. The one action is `refresh`; its stored arguments hold the
coordinates and never leave the server. The summary reads: "Weather for Raleigh: 18 °C, light rain, wind
12 km/h. Today 21°/12°, 70% chance of rain." The component shows a fixed "Weather data by
Open-Meteo.com" line (the licence asks for it); the text and its link are in the component, not the data.

### The bundled weather skill

- **A core tool, `weather(place?, days?)`**, in `Meshstead.Tools/BuiltIn`. `ToolEffect.Read`, no
  approval, 15 s. The sandbox has no network, so the core does the fetch.
- **The fetch** goes to two fixed hosts, matched exactly: `api.open-meteo.com` (forecast) and
  `geocoding-api.open-meteo.com` (place search). It uses its own handler built by
  `WebFetchTool.CreateHandler` over a `GuardedConnector`: no proxy, no redirects, no cookies. At most
  256 KB is read. Results are cached for 10 minutes by rounded coordinates. No key is needed. The request
  carries coordinates rounded to two decimals and nothing about the person. The WMO weather code is
  mapped to `condition` on the server; an unmapped code is `unknown`. An admin may point both hosts at
  their own Open-Meteo instance; the free service is for non-commercial use.
- **The person's place** is new on `Person`: `Place { Name, Region, Country, Latitude, Longitude }`,
  `Units` (metric or imperial) and `PlaceInRooms` (off by default). The person sets it in Settings by
  searching a name; the core geocodes it and stores rounded coordinates.
- **Which place.** With `place`, the tool geocodes that name. Without it, in a private chat, it uses the
  speaker's place. Without it in a shared room, it uses the speaker's place only if they switched
  `PlaceInRooms` on; otherwise it fails with "Say which place." A profile place is the person's own, and
  the visibility rule says a room uses only what its whole audience may see.
- **The skill** is `skills/bundled/weather/SKILL.md`, shipped in the image. Its index line: "weather:
  current conditions and a forecast for a place. Call the weather tool. Never write a script or guess."
  It depends on minimal skills (also 0.2). If that slips, the tool's description carries the same line.
  `PromptBuilder.WhereYouAre` says skills are not available; it changes when they ship, and stays static.
- **What the model reads** is the summary plus a short table of the days, as the tool's text. What people
  see is the card.

## 4. Charts

**The sandbox computes the rows, the agent picks the chart, the client draws it.** (The report: VisEval's
21% wrong charts from valid code; the AVI 2026 result for image models.)

- The agent's code writes a CSV, or a JSON array of flat objects, into `outputs/`.
- It then calls `show_chart(data, type, x, y, series?, stacked?, title, x_label?, y_label?,
  source_note?)`. `type` is `bar`, `line`, `area` or `scatter`. `y` is one to six column names, or one
  column with `series` naming a grouping column.
- The server reads the file through the export path of section 2 and parses it. Limits: 1 MiB, 5,000
  rows, 20 columns. It infers each column as number, date or text, and checks that every named column
  exists and that `y` is numeric. It stores the rows as a CSV artifact and emits a `chart` part: type,
  encodings, labels, columns with types, row count, the artifact id. A bad call fails with a message that
  names the columns that do exist, so the model can try again.
- The summary is computed from the rows: "Bar chart 'Revenue by month': 12 rows; revenue from 3.1 (Feb)
  to 9.4 (Nov)."

**The library is Chart.js 4**, pinned and bundled locally, drawing to a canvas.

- It has no spec language, no expressions and no data loader. That removes Vega's expression-injection
  class (CVE-2025-66648) and its fetch-on-construct.
- Tooltips, legends and labels are painted on the canvas. No model-chosen string reaches an HTML sink,
  which is where ECharts failed (CVE-2026-45249), and it sits cleanly under Trusted Types. External HTML
  tooltips and plugins are never enabled.
- The client builds the config in `chartSpec.ts` from the validated vocabulary. The part carries no
  config, no colour, no callback and no URL.
- The research notes did not verify Chart.js's behaviour under a strict CSP. The plan's first chart task
  renders one under the enforced policy of section 6 and fails on any CSP report.

**Theming.** Colours, grid and type come from the design tokens, read from CSS variables. The chart
redraws when the theme changes. Series colours are one fixed, colour-blind-safe set for each of light
and dark; the agent cannot choose colours.

**Accessibility.** The chart sits in a `figure`. The canvas has `role="img"` and the summary as its
label. Under it is "Show data": a real `table` built from the same rows, which is the long description
(W3C WAI's two-part alternative). Numbers and dates are formatted for the viewer's locale.

**Data, CSV, code.** The chart, the table and "Download CSV" all read the one artifact, through the
audience-checked fetch, so they cannot disagree. "Show code" opens the turn's step log at the code calls
that ran before the chart. It is labelled "Code this turn ran before the chart"; it does not claim more.

**Fallback.** A chart type outside the four is a matplotlib PNG through `share_file`, labelled "From the
agent's workspace". The `show_chart` description tells the agent to prefer the template for anything
factual.

## 5. Live progress and the step log

**While a turn runs**, its block shows the parts in order, then one status line: what is happening now
(the last tool, verb first), the elapsed time, and Stop. Narration is always shown. A tool call is one
compact row: label, a short argument summary, elapsed time, status. It opens to its arguments and output.
The open view follows new parts as they arrive.

**After it ends**, the answer is the message. Result parts sit under it. The rest fold into one control,
"Show N steps", where N counts tool calls. A failed turn keeps its log under `FailedTurn`.

**Streaming.** `turnDelta` stays, for the text being written now. It is not stored per token. A retry
(`turnReset`) clears only that live text and adds a `retry` part. Stored parts are never dropped; today's
reset empties the narration, and that goes.

**Reload and resume.** Loading a thread returns each running turn's parts, already filtered for the
reader, and the live text of the current step, which the core holds in memory. Every `turnPart` has a
`seq`. A client drops what it already has and refetches on a gap. A second device, or a person who joins
mid-run, gets the same state. A core restart loses only the live text of a step that will be retried
anyway.

**Approvals.** The block stays. `onApprovalRequested` no longer removes it. The approval is a part at
its place in the list, and the status line reads "Waiting for Jeff to approve terminal". People who pass
`ApprovalAuthority.CanSeeCard` get the `ApprovalCard` there. Everyone else in the room gets a row,
"Waiting for approval", with no tool arguments. Once decided, the row reads "Approved by Jeff",
"Declined" or "Expired", and stays. While the turn is parked the timer stops.

**Steering.** A message from the turn's speaker, sent in that thread while the turn runs, is given to the
model at the next step boundary, after the current calls finish, and does not start a turn of its own.
Only the speaker steers. Anyone else's message queues as its own turn, as now: folding it in would run
their words under the speaker's turn-wide approvals.

**Redaction happens before persist and before broadcast.** One `IOutputRedactor` in the core replaces
what it finds with `[redacted: kind]`. It knows exact values (provider keys, the sandbox token, box keys;
later, vault values) and patterns (PEM private keys, bearer tokens, common key prefixes). It runs on tool
content and outputs in `ExecuteToolHandler`, on step text before `TurnStepDecided` is appended, and on
the stream, which holds back its last 256 characters so a secret split across two deltas is caught. The
model's next prompt is built from the stored text, so it sees the redacted form too. One exception: a
call's arguments are stored as they ran, because the stored copy is what a redelivery sends. They are
redacted in `TurnPartsRecord` and in every payload. Pattern redaction is a net, not a guarantee (the
report); the real control is that secrets do not enter prompts.

**Reasoning.** A provider's reasoning text becomes a `reasoning` part only when the audience is one
person. It is collapsed and labelled "The model's reasoning. It may be wrong." In a shared room it is not
stored and not sent; hiding it in the client would not be enough. An admin can switch it off everywhere.

## 6. Renderer security baseline

**Markdown.** markdown-it keeps `html: false`. DOMPurify moves from the `html` profile to an explicit
list:
- `USE_PROFILES: { html: true }` with no SVG and no MathML.
- `FORBID_TAGS`: `img` (except as below), `picture`, `source`, `video`, `audio`, `iframe`, `object`,
  `embed`, `form`, `input`, `button` (except the renderer's own), `style`, `link`, `meta`, `base`.
- `FORBID_ATTR`: `style`, `srcset`, `ping`, `formaction`, `background`.
- `ALLOWED_URI_REGEXP` admits `https:` and `mailto:` only, with a linear-time pattern.
- `RETURN_TRUSTED_TYPE: true`. Sanitizing runs last, after highlighting, and its output goes into
  `v-html` untouched. Attribute changes happen in the `uponSanitize*` hooks, not after; today's
  `afterSanitizeAttributes` hook moves.
- No Mermaid and no KaTeX in 0.2.

**Images.** An `img` is emitted only for this thread's artifact route. Any other same-origin path is
refused, so the model cannot make a viewer's browser call an API. A remote image is never loaded in the
page. Its card shows the alt text and the full decoded host, and offers "Open link", which follows the
link rules. This tightens tonight's tap-to-load: an in-page load cannot coexist with `img-src 'self'`,
and in a room each tap is a fetch the agent may have been steered to cause. `data:` images are refused.

**Links.** `target="_blank"`, `rel="noopener noreferrer nofollow"`. When the text is not the address, the
host follows the text: "the report (example.com)". A link with a query string, a fragment or user-info
opens a notice first, showing the whole decoded address, saying the agent wrote it and it may carry
things from the conversation. Nothing an agent writes is ever unfurled or previewed.

**Invisible Unicode.** Tag characters (U+E0000–E007F), zero-width and directional marks (U+200B–200F,
U+202A–202E, U+2060–2064, U+2066–2069, U+FEFF) and variation selectors, other than one U+FE0F after an
emoji, are drawn as visible badges in text and code. An address containing any is not made a link. Copy
buttons copy the visible text and say how many hidden characters were left out.

**No automatic fetch of a model-chosen URL**, anywhere: not an image, a preview, a font, or a card field.

**The CSP**, sent by the core on every page:

```
default-src 'none';
script-src 'self';
style-src 'self';
img-src 'self' blob:;
font-src 'self';
connect-src 'self';
worker-src 'self';
manifest-src 'self';
frame-src 'none';
frame-ancestors 'none';
object-src 'none';
base-uri 'none';
form-action 'self';
require-trusted-types-for 'script';
trusted-types dompurify vue;
report-uri /api/csp-report
```

- There is no nonce: the build has no inline script, so `'self'` is the whole allowance.
- No host other than Meshstead's appears, ever. Allowlists were the fixes that were bypassed (the report).
- Where a browser does not let `'self'` cover the hub's WebSocket, the configured public origin's `wss:`
  address is added to `connect-src`.
- It ships as `Content-Security-Policy-Report-Only` first and is enforced before 0.2 is tagged. Reports
  are logged per room. Self-hosters get overrides in configuration, with these as the defaults.
- Two things to confirm in report-only: that nothing in the UI kit needs inline styles, and the exact
  Trusted Types policy names Vue and DOMPurify register.

## 7. Image generation

Not in 0.2. It arrives as a plugin with the SDK (0.3 or later), as a tool registered as an image
generator. The server then stamps `generated` provenance with the model's name and the prompt; the tool
cannot choose another class. The badge "AI-generated image · model" is always visible, in the chat and
the viewer, because embedded marks do not survive a screenshot. The prompt opens on a tap. The tool's
description says it is never for charts, figures or anything factual, and points at `show_chart`: 99 of
100 generated infographics in the AVI 2026 study were misleading (the report). An image the person
insists on is labelled "Illustration, not data". C2PA manifests on downloads can follow; the badge is the
control.

## 8. Multi-person privacy

One rule covers all of it: a part carries a visibility, and every send, load and fetch is checked for
that viewer against the org as it is now.

| Item | Who gets it | Joined later | Telegram (0.3) |
|---|---|---|---|
| Narration, tool-call rows | Room members who pass the step's `SourceTags`, the rule `CanSeeCard` uses | The same check, made now | Not sent; a status only |
| Tool arguments and output | Arguments as narration; output by its own visibility, else "withheld" | The same | Not sent |
| Approval | Card to those who may see it; a bare row to the rest | A row; a card only if in the audience it was made for | The summary, to people who may approve |
| File, image | Checked at every fetch; removal revokes at the next one | May fetch if the rule passes now | Bytes uploaded by the core to chats whose whole audience passes |
| Card | Per-connection send; data never wider than its part | Gets the latest revision | The summary, in that person's units |
| Chart | Rows fetched through the artifact check | The same | The summary, plus a PNG only if drawn server-side later |
| Reasoning | One-person audiences only | Never | Never |
| Card action | Runs as the clicker, with their rights | May click if they may see the part | No actions |

Three more rules:
- A profile place is the person's own (section 3). It reaches a room only by their switch.
- A room workspace's files carry the workspace's tags. A tag rule added later hides them from then on.
- A room's agent context is what its least-trusted member may see. Audience scoping does not stop a URL
  from carrying one member's data out through another's browser (the report); section 6 does.

## 9. Tests that matter

Server tests run against real Postgres, in the leak suite's style. Each has a control.

- `a_file_outside_outputs_is_not_shared` (control: the same file under `outputs/` is).
- `a_link_in_outputs_that_points_outside_is_not_followed` (control: a regular file beside it is shared).
- `a_shared_file_survives_its_workspace_being_reset`.
- `a_removed_member_cannot_fetch_a_rooms_file` (control: they could a moment before).
- `a_file_from_a_private_workspace_never_appears_in_a_shared_room`.
- `an_artifact_id_from_another_thread_fetches_nothing` (control: its own thread serves it).
- `a_card_that_fails_its_schema_is_not_stored_or_sent` (control: a valid one is both).
- `a_stored_turn_part_added_payload_from_0_2_still_reads` (a pasted JSON fixture, not a round trip).
- `a_card_action_runs_the_stored_arguments_not_the_posted_ones`.
- `a_card_action_by_someone_who_cannot_see_the_card_is_refused` (control: the asker's click runs).
- `weather_without_a_place_in_a_room_fails_unless_the_speaker_shares_theirs` (control: a private chat).
- `the_weather_fetch_reaches_only_open_meteo` (control: the transport records the one host).
- `a_chart_naming_a_column_that_is_not_there_fails_and_names_the_real_ones`.
- `a_secret_in_tool_output_is_in_no_event_document_or_hub_payload` (control: an ordinary word is in all
  three).
- `a_secret_split_across_two_deltas_is_never_sent`.
- `reasoning_is_not_stored_or_sent_in_a_shared_room` (control: it is stored in a private chat).
- `a_message_from_someone_else_does_not_steer_the_speakers_turn` (control: the speaker's does).
- `a_person_who_joins_mid_run_sees_the_same_parts_as_one_who_watched`.
- `an_old_thread_gets_a_step_log_when_the_projection_is_rebuilt`.

Front-end tests:
- `an approval keeps the run block and its narration` (control: today's store drops it).
- `a retry clears the live text and keeps every stored part`.
- `an unknown card type draws its summary`.
- `a remote image is never fetched` (control: this thread's artifact is).
- `a reference-style image gets the same card as an inline one`.
- `a link with a query string opens the notice first` (control: a bare link opens directly).
- `hidden characters show as badges and are left out of a copy`.
- One Playwright test loads a chat with a card, a chart and an image under the enforced CSP and fails on
  any report.

## Still open

1. **Remote images.** Section 6 ends tap-to-load in favour of "Open link". Keeping it means
   `img-src https:`, which gives up the backstop. Jeff's call.
2. **`PlaceInRooms` off by default.** Safe, but "what's the weather?" in the family room then asks which
   place until each person flips a switch.
3. **The JSON Schema validator for .NET.** JsonSchema.Net is the fit for 2020-12; its licence terms need
   checking before it goes into an open-source core.
4. **Did code write the chart's rows?** The agent can still type a CSV with `write_file`. The chart could
   say which tool last wrote its data file, if the workspace tools record that.
5. **Image metadata.** Whether to strip EXIF (location) from shared and uploaded images.
6. **Artifact retention.** "Delete this chat" should delete its artifacts; whether anything expires sooner.
7. **Known-URL gate.** Showing the notice only for addresses that did not come from a person or a tool
   result needs the server to track them. Worth measuring how often the plain notice fires first.
8. **How often local models pick the wrong chart type or columns**, and whether one automatic retry is
   enough. Measure once the channel exists.
