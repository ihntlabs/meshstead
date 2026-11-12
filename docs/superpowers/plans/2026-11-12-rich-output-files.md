# Rich Output: Files and Images Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** An agent can put a file from its workspace's `outputs/` folder into the chat with `share_file`. The file is copied out of the sandbox without following any link, stored by the core, and shown under the turn's answer: an image inline, a text file as a preview, anything else as a row with Download. Every fetch is checked against who may see it now.

**Architecture:** One typed channel. A tool returns `ToolResult.Outputs` (here only `FileOutput`). `ExecuteToolHandler` checks each one and carries what survives on `ToolExecuted.Parts`. The agent module appends one `TurnPartAdded` per part, straight after the call's `ToolCallCompleted`, in the same write. An inline projection turns each file part into a `ChatArtifact` document, which is the record of the file. The bytes live under `<DataDir>/artifacts/<thread>/<id>`. The sandbox gets one new operation, export, which runs inside the workspace container: `python3 -I -S` opens each path segment with `O_NOFOLLOW` relative to the one before it. The browser gets parts live as `turnPart` and on load from `GET /api/threads/{threadId}/files`, and fetches bytes from `GET /api/threads/{threadId}/artifacts/{id}`.

**Tech Stack:** .NET 10, WolverineFx 6.64 + Marten 9.59 (core), ASP.NET Core minimal APIs and rootless Podman through `Docker.DotNet.Enhanced` (sandbox service), Python 3 from the existing runtime image (inside workspace containers only), xunit.v3 on MTP + Alba + Testcontainers, Vue 3 + Pinia + shadcn-vue + Vitest.

**Spec:** `docs/superpowers/specs/2026-11-12-rich-agent-output-design.md`: §2 in full, §1 only as far as file parts need it, and the rows of §8 and §9 that concern files. Names and routes are chosen so that `docs/superpowers/specs/2026-11-12-shared-files-design.md` (the files panel and saved artifacts) can build on them. Nothing of that design is planned here.

## Scope

**In:** `TurnPartAdded` with the full §1 envelope (only `Kind = "file"` is ever written); `ToolResult.Outputs` / `ToolOutput` / `FileOutput`; the output checks in `ExecuteToolHandler`; `ToolExecuted.Parts`; the hub's `turnPart`; everything in §2; the backup; the README note.

**Out (later plans):** `TurnPartsRecord` and the step log (§5), cards and the weather skill (§3), charts (§4), reasoning, the output redactor, the renderer baseline and CSP (§6), image generation (§7), uploads, the files panel and saved artifacts, delete-this-chat, and Telegram. The fetch route sends its own headers (§2). It is not the page CSP.

## Rulings (Claude's call, for the owner to overrule)

1. **How this relates to the existing `Artifact`.** `Artifact` / `ArtifactStore` / `artifact_read` (`src/Meshstead.Tools/Artifacts`) stay as they are. They hold long tool results as text, and the model reads them. A shared file is a new document type, `ChatArtifact` (the follow-on design's term for "a file part in one thread"), in `src/Meshstead.Core/Artifacts`. Its bytes are behind `IArtifactFileStore`. The two never share a table or an id shape: a spilled result's id is `"{turn:N}:{callId}"`, and a chat artifact's id is 32 lowercase hex characters. `artifact_read` given a chat artifact's id answers its usual `NotHere` (pinned in Task 5). *Why:* one holds text for the model, the other holds bytes for people, and the visibility each one checks against is different (the turn's audience versus one viewer). *Cost if wrong:* merging later means a document migration, but no event changes.
2. **`ChatArtifact` is projected from `TurnPartAdded`. The tool does not write it.** So a file exists in the chat exactly when its part does. A reply that is dropped (the call was no longer open) leaves bytes and no record. The spec's "room, circle" are read from the thread, never copied. *Cost if wrong:* nothing that can be seen. Orphaned bytes (Known gaps) are removed with their thread.
3. **A file part's `PartId` is its artifact id**: 128 random bits as 32 lowercase hex characters (`RandomNumberGenerator`). That id is the projection's identity, the folder name on disk and the route segment, and it is safe as all three by construction.
4. **Media type from the bytes (§2), with one addition.** The bytes alone cannot tell Markdown from CSV. So the server decides only *image / text / JSON / other*. A text file's preview is always drawn as plain text, whatever its name says. A name can therefore never change how a file is treated.
5. **EXIF ("Still open" 5): not stripped in this plan.** Bytes are stored and served exactly as exported, and the stored SHA-256 is the file's own. *Why:* today a file can reach `outputs/` only from code the agent ran in a sandbox with no network, and that output (a plot, a resize) carries no location. A person's photo has no way in until uploads exist. Stripping would change the hash and drop orientation. **The uploads plan must strip GPS and EXIF from person-supplied images.** It is recorded there as a requirement, not as a gap here. *Cost if wrong:* an image whose metadata holds a location, copied into a workspace some other way, is shared with everyone who can see that workspace's files. They could already read the file itself.
6. **Retention ("Still open" 6): a chat artifact lives exactly as long as its thread.** Nothing expires sooner. Bytes are stored per thread (`artifacts/<thread:N>/`), and `IArtifactFileStore.DeleteThreadAsync` exists and is tested, so delete-this-chat can remove one folder and the thread's `ChatArtifact` documents. *Why:* the 500 MB-per-thread cap bounds each thread, and an expiry would break old messages, which §2 forbids ("never breaks an old message"). *Cost if wrong:* disk grows with the number of threads, with no install-wide cap (Known gaps). The backup grows with it.
7. **`share_file` is `ToolEffect.Write`.** It changes nothing in the workspace, but it publishes, and Write makes it run at most once per call id (`ToolRun`). A redelivered call is answered from its run, with the same parts. It needs no approval, and optional (listening) turns are not offered it.
8. **Provenance is stamped by `ExecuteToolHandler`, from the tool's name.** `FileOutput` carries only an artifact id and a title. `share_file` gets `supplied` by `workspace`. Any other tool that returns a `FileOutput` gets `supplied` by `tool`, labelled "Fetched by {tool}". No tool can choose its own class.
9. **Reload uses the follow-on design's route**, `GET /api/threads/{threadId}/files`. It answers the same `TurnPartView` shape the hub sends, so the client has one code path. The panel plan can add fields to it.
10. **Download is `<a href download="{title}">`** on the same route. There is no download query parameter. The route sends exactly §2's headers.

## Global Constraints

- **Test-first, with a mutation proof.** Write the test and watch it fail for the stated reason. Implement, and watch it pass. Then, for every test that carries a control, break the one line of the protection it guards (drop the `O_NOFOLLOW`, skip the `CanSee`, skip the thread match) and see that test go red while its control stays green. Restore the line. Say in the task report which line you broke. **A test that cannot fail on the bug it is named for is a finding, not a nit.**
- **Where tests run.** `dotnet test --solution Meshstead.slnx` locally, or on the preview host with `.superpowers/remote-test.sh <worktree> tests/Meshstead.Web.Tests --filter-class "*Name*"` (also `tests/Meshstead.Sandbox.Tests`). Run every test in the **foreground**: never background a test run and wait on it. Seal tests need rootless Podman. Without it they fail with the install message and are never skipped. Web: `cd web && pnpm test` (judge by the exit code).
- **Never push, merge or deploy.** Commit on the working branch only.
- **The visibility rule is unchanged and fails closed.** A part's visibility is exactly the final visibility of the `ToolExecuted` that carried it. A `ChatArtifact` is read only through `ChatArtifactStore`, which decides with `VisibilityPolicy.CanSee(viewer, RecordVisibility.From(...), <circle now>)`. A viewer who is not in the thread's room now, an id from another thread, a missing id and a hidden one all answer the **same** 404. The id is not a capability.
- **The seal is unchanged.** The sandbox service still never opens a workspace file on its own filesystem: export is a command inside the workspace container. Its argv is fixed text plus the path's segments as separate arguments, never a shell string. `Meshstead.Sandbox` gains no package reference.
- **Module rule:** `Meshstead.Agent` and `Meshstead.Tools` never reference each other. The new Core types (`Meshstead.Artifacts`) are used by both, and by Web.
- **Wire compatibility:** `ToolExecuted` keeps `[MessageIdentity("meshstead.tool.executed.v1")]`. `Parts` is trailing and optional, and a message without it reads as no parts. The stored event name is `turn_part_added`, forever. `DataJson` is a string, versioned by `Kind` and `KindVersion`. File version 1, once shipped, is never edited.
- **Limits** (settings, `Meshstead:Artifacts`): `MaxFileBytes` **26,214,400** (25 MB), `MaxFilesPerTurn` **10**, `MaxThreadBytes` **524,288,000** (500 MB). Constants: an image shows inline up to **1,048,576** bytes (1 MiB); text gets a preview up to **2,097,152** bytes (2 MiB); the sandbox's export cap `SandboxLimits.MaxExportBytes` is **104,857,600** (100 MiB), and `MaxFileBytes` may not exceed it; a summary is at most **500** characters; a title is at most **120** characters.
- **Fixed texts** (copy them exactly). `share_file` success: `Shared as '{title}'. It shows in the chat; don't link it.` Summary: `File: {title}, {size}, {label lower-cased first letter}`. Labels: `From the agent's workspace` and `Fetched by {tool}`.
- **Secrets and contents are never logged.** Log the workspace key, thread id, artifact id, sizes and exit codes only. Never log file bytes, titles or paths.
- **Read the relevant Critter Stack skill in `~/.claude/skills/` before Marten or Wolverine code:** `marten-projections-multi-stream` (Task 5), `marten-event-versioning-and-upcasting` (Tasks 5–6), `wolverine-http-fundamentals` (Task 9: `IResult` is used only by the fetch route, the skill's own exception for streaming content), `wolverine-testing-integration-marten`.
- Each Wolverine HTTP endpoint lives in its own file (`LayoutTests`). After a task that adds a handler or an endpoint, run `cd src/Meshstead.Web && dotnet run -- codegen write` → exit 0 (`Internal/Generated` is git-ignored).
- No new NuGet or npm package. No personal names in code, tests or copy: tests say owner, member, guest.
- **Implementer marks are binding.** `Implementer: Pi` tasks are followed literally. If one needs a decision this plan doesn't make, stop and report. **Review is sized to risk:** Task 3 is the sandbox boundary (deepest review). Tasks 5, 6, 8 and 9 are the privacy path and event-sourced state (deep review). Pi tasks get a diff read and the gates re-run.

## Review Focus

1. **A path that leaves `outputs/` through a link the check doesn't see.** Examples: `outputs` itself replaced by a link to `.`; a link in a middle segment; a link swapped in between a check and an open; a FIFO that would hang the read; Python's user site-packages, in the agent-writable `$HOME`, planting code that runs before the export. Expected: only a regular file reached through real folders is exported, the answer comes within the budget, and planted code never runs. → Task 3 `outputs_itself_being_a_link_is_refused`, `a_link_in_a_middle_segment_is_refused`, `a_fifo_is_refused_not_a_hang`, `a_planted_usercustomize_does_not_run` (the race is closed by construction: every open is `openat` on the folder opened before it, so there is no check-then-open).
2. **A file reaching someone the rule wouldn't allow now.** Examples: a member removed after the share; a tag rule added later; a guest added later to a shared room whose workspace was written without a guest (the file is room-scoped, so only the part's `WrittenWithoutGuest` mark keeps it from them, unless the org's "guests see earlier files" option is on); an id pasted into another thread's URL; a person's private chat file asked for through a group thread. Expected: every fetch, listing and live part is decided for that viewer, against the circle as it is now. → Task 9 `a_removed_member_cannot_fetch_a_rooms_file`, `a_tag_rule_added_later_hides_a_rooms_file`, `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest`, `turning_the_option_off_again_hides_the_file_from_the_guest`, `an_artifact_id_from_another_thread_fetches_nothing`; Task 7 `a_file_from_a_workspace_written_without_a_guest_is_marked_so`; Task 8 `a_turn_part_is_sent_only_to_connections_that_may_see_it`.
3. **A model-chosen title or bytes that try to become markup or headers.** Examples: a title holding a CR/LF, quotes, `../` or bidirectional marks; an HTML page named `photo.png`; an SVG with a script; a PNG header followed by HTML. Expected: the title is text in one header parameter, and nothing but the four image types is served as anything other than a `text/plain` or `application/octet-stream` attachment. → Task 1 `html_named_like_an_image_is_text`, `a_title_cannot_carry_control_or_hidden_characters`; Task 9 `a_title_with_a_newline_cannot_add_a_header`, `an_svg_is_served_as_a_text_attachment`.
4. **Limits at their edges.** Examples: a file of exactly 25 MB and one of 25 MB + 1 byte; the 10th and 11th file in one reply; a thread at 499 MB sharing a 2 MB file. Expected: the edge passes, one over fails and says which limit, and nothing over the limit is left on disk. → Task 2 `a_write_one_byte_over_the_cap_keeps_nothing`; Task 7 `the_tenth_file_in_a_reply_is_shared_and_the_eleventh_is_not`, `a_file_that_would_take_the_thread_over_500_mb_is_not_shared`, `a_file_of_exactly_the_limit_is_shared`.
5. **A share interrupted or repeated.** Examples: the sandbox goes down mid-copy; the call is delivered twice; the turn ends before the reply lands; an older sandbox without the export route. Expected: no half-written file is ever served, a redelivery adds no second part, and an old sandbox gives a plain sentence. → Task 2 `a_cancelled_write_leaves_no_partial_file`; Task 6 `a_redelivered_reply_adds_its_parts_once`; Task 4 `a_sandbox_without_export_says_it_is_older_than_the_core`; Task 7 `a_sandbox_failure_mid_copy_shares_nothing`.

## Known gaps, accepted

- **Parallel `share_file` calls in one step can exceed the turn's 10 files or the thread's 500 MB.** Each call checks against parts already appended, and calls in the same step don't see each other. The excess is bounded by the step's calls (at most 8 run at once).
- **Orphaned bytes.** A share whose reply is dropped (the turn ended, or the tool was given up on after copying) leaves its bytes on disk with no record. They are invisible, count against no limit, and go when the thread is deleted.
- **No install-wide disk cap on artifacts** (Ruling 6). Keep `/data` on a filesystem whose filling does not stop Postgres, as for the sandbox.
- **The export is buffered, not streamed:** the sandbox service holds up to `MaxFileBytes` + 21 bytes in memory per export, and the core streams from the sandbox's response to disk. Eight exports at once can cost the sandbox service about 200 MB.
- **A link the model writes to an artifact route in its prose** is rendered by today's markdown rules. The fetch is still checked for the viewer. §6 (a later plan) makes `img` accept only this thread's route.
- **A hard link inside the workspace** is a regular file, and it is shared. It can only name a file on the workspace volume, which the agent could copy anyway.

## File Structure

```
src/Meshstead.Core/Artifacts/          (new; namespace Meshstead.Artifacts)
  ArtifactIds.cs  MediaSniffer.cs  ArtifactTitles.cs  FilePartData.cs  ArtifactSettings.cs
  IArtifactFileStore.cs  FileSystemArtifactFileStore.cs  ChatArtifact.cs (document + projection)  ChatArtifactStore.cs
src/Meshstead.Core/Rooms/TurnStepEvents.cs     + TurnPartAdded, TurnPartKinds
src/Meshstead.Abstractions/Tools/ToolContracts.cs   + ToolOutput, FileOutput, ToolResult.Outputs
src/Meshstead.Messages/ToolMessages.cs         + PartOutput, ToolExecuted.Parts
src/Meshstead.SandboxProtocol/SandboxContracts.cs   + SandboxLimits.MaxExportBytes / ExportSeconds, ExportQuery
src/Meshstead.Sandbox/  ExportArgv.cs (new)  ISandboxRunner.cs  PodmanSandboxRunner.cs  SandboxApi.cs
src/Meshstead.Tools/    ExecuteToolHandler.cs  Outputs/ToolOutputChecks.cs (new)  Sandbox/ShareFileTool.cs (new)
                        Sandbox/ISandboxClient.cs  Sandbox/SandboxClient.cs  ToolsServices.cs
src/Meshstead.Agent/Turns/  ToolReplyHandlers.cs  ITurnNotifier.cs
src/Meshstead.Web/      Program.cs  Chat/HubTurnNotifier.cs  Chat/TurnPartView.cs  Chat/FetchArtifact.cs  Chat/ListFiles.cs
deploy/backup.sh  README.md
web/src/features/chat/  types.ts  api.ts  store.ts  lib/grouping.ts
                        components/TurnFiles.vue  FileTextPreview.vue (new)  ImageViewer.vue  Conversation.vue
tests/Meshstead.Core.Tests/Artifacts/          MediaSnifferTests.cs  ArtifactTitleTests.cs  FilePartDataTests.cs  FileStoreTests.cs
tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs (+ export cases)   Seal/ExportTests.cs
tests/Meshstead.Web.Tests/  Api/TurnPartTests.cs  Api/ShareFileTests.cs  Api/ArtifactFetchTests.cs  Leak/FileLeakTests.cs
                            Api/HubTests.cs (+)  Seal/SandboxEndToEndTests.cs (+)  FakeSandbox.cs (+ export)  Architecture/ReadPathTests.cs (+)
web/tests/  TurnFiles.spec.ts  chatStore.spec.ts (+)  ImageViewer.spec.ts  grouping.spec.ts (+)
```

---

### Task 1: Artifact ids, media sniffing, titles and the file part's data

**Implementer: Claude.** This decides what is served as an image, so it is not a plain table task.

**Files:**
- Create: `src/Meshstead.Core/Artifacts/ArtifactIds.cs`, `MediaSniffer.cs`, `ArtifactTitles.cs`, `FilePartData.cs`
- Test: `tests/Meshstead.Core.Tests/Artifacts/MediaSnifferTests.cs`, `ArtifactTitleTests.cs`, `FilePartDataTests.cs`

**Interfaces (namespace `Meshstead.Artifacts`):**
- Produces:
  - `static class ArtifactIds { static string New(); static bool IsValid(string? id); }`. `New` is `Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))`. `IsValid` matches `^[0-9a-f]{32}\z`.
  - `enum FileDisplay { Image, Text, Download }`; `sealed record Sniffed(string MediaType, FileDisplay Display, bool Source)`.
  - `static class MediaSniffer { const long InlineImageBytes = 1_048_576; const long TextPreviewBytes = 2_097_152; static Sniffed Sniff(ReadOnlySpan<byte> head, long size, Func<bool> wholeIsUtf8Text, Func<bool> wholeIsJson); }`. The rules, in order:
    1. Magic bytes: `89 50 4E 47 0D 0A 1A 0A` → `image/png`; `FF D8 FF` → `image/jpeg`; `GIF87a` / `GIF89a` → `image/gif`; `RIFF` + 4 bytes + `WEBP` → `image/webp`. Display is `Image` when `size ≤ InlineImageBytes`, otherwise `Download`.
    2. Otherwise, when `size ≤ TextPreviewBytes` and `wholeIsUtf8Text()` (strict UTF-8 that throws on invalid input, with no NUL): if the text after an optional BOM and whitespace starts, case-insensitively, with `<!doctype html`, `<html`, `<svg` or `<?xml`, the result is `text/plain`, `Text`, `Source = true`; else if `wholeIsJson()` (the root is an object or an array) → `application/json`, `Text`; else `text/plain`, `Text`.
    3. Otherwise `application/octet-stream`, `Download`.
  - `static class ArtifactTitles { const int MaxLength = 120; static string Clean(string? title, string fileName); }`. It removes C0/C1 control characters and the hidden marks U+200B–200F, U+202A–202E, U+2060–2064, U+2066–2069 and U+FEFF. It replaces `/` and `\` with `-`, trims, and cuts at 120 with `TextCuts.End`. When that leaves nothing, it uses the cleaned `fileName`; when that is also empty, `file`.
  - `sealed record FileProvenance(string Class, string By, string? Tool, string Label)` with `static FileProvenance Workspace()` (`supplied`, `workspace`, null, `From the agent's workspace`) and `static FileProvenance FromTool(string tool)` (`supplied`, `tool`, tool, `Fetched by {tool}`).
  - `sealed record FilePartData(string ArtifactId, string Title, string MediaType, long Size, string Sha256, FileDisplay Display, bool Source, FileProvenance Provenance)` with `string ToJson()` (camelCase, with `display` as a lowercase string), `static FilePartData? TryParse(string json)` (null on anything malformed, never throws), and `string Summary()` → `File: {title}, {size}, {label with its first letter lower-cased}`, cut to 500 characters.
  - `static string FileSizes.Text(long bytes)`: under 1,024 → `"{n} bytes"`; under 1,048,576 → whole KB rounded down (`"84 KB"`); otherwise MB with one decimal (`"3.2 MB"`), invariant culture.
  - `const string TurnPartKinds.File = "file"; const int TurnPartKinds.FileVersion = 1;`. This one lives in `Meshstead.Rooms`, in `TurnStepEvents.cs`, and is created here.

- [ ] **Step 1: Write the failing tests.**
  `MediaSnifferTests`: `[Theory] the_four_image_types_are_known_by_their_bytes` (one 16-byte head per type → its type, `Image`); `an_image_over_one_mib_is_a_download_row` (size 1,048,577 → `Download`, type unchanged); `html_named_like_an_image_is_text` (`<!DOCTYPE html>…` → `text/plain`, `Source`); `[Theory] svg_and_xml_are_source_text` (each of the four openings, with a leading BOM and spaces); `a_png_header_followed_by_html_is_a_png` (the magic bytes win, and it is served as an image, which the browser decodes as an image only); `json_is_known_by_parsing` (`{"a":1}` → `application/json`; `{"a":` → `text/plain`); `invalid_utf8_or_a_nul_is_a_download`; `text_over_two_mib_is_a_download` (2,097,153 bytes of ASCII → `application/octet-stream`).
  `ArtifactTitleTests`: `a_title_cannot_carry_control_or_hidden_characters` (`"a\r\nSet-Cookie: x"` → no CR/LF; `"x‮gnp.exe"` → no U+202E); `slashes_become_dashes`; `a_blank_title_falls_back_to_the_file_name`; `a_title_is_cut_at_120_without_splitting_a_surrogate_pair`.
  `FilePartDataTests`: `the_summary_reads_as_the_spec_says` (`plot.png`, 86,016 bytes, workspace → `File: plot.png, 84 KB, from the agent's workspace`); `[Theory] sizes_read_as_people_say_them` (500 → `500 bytes`, 86,016 → `84 KB`, 3,355,443 → `3.2 MB`); `json_round_trips_and_garbage_is_null`; `ids_are_32_lowercase_hex_and_random` (two `New()` differ; `IsValid` refuses uppercase, 31 characters, and `../x`).
- [ ] **Step 2: Run** `dotnet test --project tests/Meshstead.Core.Tests` → FAIL: `Meshstead.Artifacts` does not exist.
- [ ] **Step 3: Implement** the signatures above.
- [ ] **Step 4: Run** → PASS. Mutation proof: drop the `<svg` opening → `svg_and_xml_are_source_text` goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(artifacts): ids, media type from the bytes, titles, file part data"`

---

### Task 2: The file-bytes store and the limits as settings

**Implementer: Claude** (persistence)

**Files:**
- Create: `src/Meshstead.Core/Artifacts/ArtifactSettings.cs`, `IArtifactFileStore.cs`, `FileSystemArtifactFileStore.cs`
- Modify: `src/Meshstead.Web/Program.cs` (bind and register), `tests/Meshstead.Web.Tests/MeshsteadFixture.cs` (a temporary root per fixture)
- Test: `tests/Meshstead.Core.Tests/Artifacts/FileStoreTests.cs`

**Interfaces:**
- Produces (namespace `Meshstead.Artifacts`):
  - `sealed class ArtifactSettings { const string Section = "Meshstead:Artifacts"; string? Root; long MaxFileBytes = 26_214_400; int MaxFilesPerTurn = 10; long MaxThreadBytes = 524_288_000; void Validate(); }`. `Validate` throws `InvalidOperationException`, naming the setting, for any limit ≤ 0 and for `MaxFileBytes > 104_857_600`. The literal is repeated here because Core does not reference the sandbox protocol; this task's tests and Task 3's each pin `104_857_600`.
  - `sealed record StoredFile(long Size, string Sha256)` (lowercase hex).
  - `interface IArtifactFileStore`:
    - `Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)`. It copies into `<id>.partial` (`FileMode.CreateNew`, Unix mode 0600, folders 0700), hashing as it goes. It returns null and keeps nothing when the source passes `maxBytes`. It deletes the partial on any exception, cancellation included. Then it flushes and renames to `<id>`.
    - `Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct)`: null when absent.
    - `Task DeleteAsync(Guid threadId, string artifactId)`.
    - `Task DeleteThreadAsync(Guid threadId)`: for delete-this-chat (Ruling 6).
    - Every method throws `ArgumentException` unless `ArtifactIds.IsValid(artifactId)`.
  - `FileSystemArtifactFileStore(ArtifactSettings settings)`. The layout is `<Root>/<threadId:N>/<artifactId>`.
  - In `Program.cs`, `Root` defaults to `Path.Combine(config["Meshstead:DataDir"] ?? "/data", "artifacts")`, `Validate()` runs at startup, and both are registered as singletons.

- [ ] **Step 1: Write the failing tests** (on a temporary folder):
  `bytes_come_back_exactly_with_their_size_and_hash` (3 MB of random bytes); `a_write_of_exactly_the_cap_is_kept`; `a_write_one_byte_over_the_cap_keeps_nothing` (null, and the thread folder holds no `<id>` and no `.partial`); `a_cancelled_write_leaves_no_partial_file` (a source that blocks, then is cancelled); `a_bad_id_is_refused_before_any_path_is_built` (`../../etc/passwd`, `ABC…`); `files_are_readable_only_by_the_owner` (Unix only: 0600 and 0700); `deleting_a_thread_removes_its_folder_and_nothing_else` (control: another thread's file still reads); `[Theory] settings_out_of_range_refuse_to_start`.
- [ ] **Step 2: Run** → FAIL: the types do not exist.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** Core tests → PASS. Run Web tests → PASS: the fixture sets `Meshstead:Artifacts:Root` to a temporary folder deleted on dispose. Mutation proof: skip the partial's delete in the catch → `a_cancelled_write_leaves_no_partial_file` goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(artifacts): a per-thread store for shared file bytes, limits as settings"`

---

### Task 3: The sandbox's export operation

**Implementer: Claude** (the sandbox boundary; deepest review)

**Files:**
- Create: `src/Meshstead.Sandbox/ExportArgv.cs`
- Modify: `src/Meshstead.SandboxProtocol/SandboxContracts.cs`, `src/Meshstead.Sandbox/ISandboxRunner.cs`, `PodmanSandboxRunner.cs`, `SandboxApi.cs`, `tests/Meshstead.Sandbox.Tests/Api/FakeRunner.cs`
- Test: `tests/Meshstead.Sandbox.Tests/Api/SandboxApiTests.cs` (export cases), `tests/Meshstead.Sandbox.Tests/Seal/ExportTests.cs`

**Interfaces:**
- Produces:
  - Protocol: `SandboxLimits.MaxExportBytes = 104_857_600`, `SandboxLimits.ExportSeconds = 45`; `static class ExportQuery { const string Path = "path"; const string Max = "max"; }`.
  - Route: `GET /v1/workspaces/{key}/exports?path=<path inside outputs/>&max=<bytes>`. On success: 200, `application/octet-stream`, `Content-Length` = size, and the body is exactly the file's bytes. Refusals are problems with these titles:
    - 404 `NothingThere`.
    - 400 `NotAFile` (also for `.`, a folder, a FIFO or a device).
    - 400 `IsALink` = `"That is a link. Links aren't followed: share the file itself."`
    - 400 `CantBeRead`.
    - 400 `TooLarge` = `"The file is larger than the most that can be shared."`
    - 400 `Changed` = `"The file changed while it was being shared. Try again."` (the byte count read differs from the size first reported).
    - 400 for a bad key, a bad path (`SandboxPath.TryNormalize`), or `max` outside 1..`MaxExportBytes`.
  - `ISandboxRunner.RunRawAsync(RunSpec spec, CancellationToken ct) → Task<RawRunResult>`, with `sealed record RawRunResult(int ExitCode, ReadOnlyMemory<byte> Stdout, string Stderr, bool TimedOut, bool OutputCut, CheckpointState Checkpoint = CheckpointState.None)`. In `PodmanSandboxRunner`, `RunAsync` becomes `RunRawAsync` with stdout decoded by `OutputText.Decode` (unchanged behaviour). `CapturedOutput` gains a raw result. `FakeRunner` gets `Func<RunSpec, RawRunResult>? OnRunRaw`.
  - `ExportArgv.For(IReadOnlyList<string> segments, long max) → IReadOnlyList<string>` = `["/usr/bin/python3", "-I", "-S", "-c", Script, max, "outputs", ..segments]`. The segments come from the normalized path split on `/`. `Script` is fixed text that:
    1. Opens `argv[2]` (`outputs`) relative to the working folder (`/workspace`) with `O_RDONLY | O_DIRECTORY | O_NOFOLLOW`.
    2. Opens each middle segment with the same flags and `dir_fd` = the folder opened before it.
    3. Opens the last segment with `O_RDONLY | O_NOFOLLOW | O_NONBLOCK` and `dir_fd`.
    4. Exits 47 on `ELOOP` or on `ENOTDIR` caused by a link, 44 on `ENOENT`, 46 on `EACCES`.
    5. Runs `fstat` and exits 45 unless `S_ISREG`, and 48 when `st_size > max`.
    6. Writes `st_size` and a newline, then up to `st_size + 1` bytes read from the descriptor.

    `-I -S` keeps Python from reading the environment, the user site-packages (in the agent-writable `$HOME`) and the working folder. The API maps exit codes 44–48 to the titles above. The run's budget is `ExportSeconds`, and its `MaxOutputBytes` is `21 + max + 1`. Logging is as for the other file operations: key, exit, sizes.

- [ ] **Step 1: Write the failing tests.**
  API (`FakeRunner`): `export_argv_passes_each_segment_as_its_own_argument` (`outputs/a b/c.png` → the last three argv items are `outputs`, `a b`, `c.png`; argv[0..3] is exactly `/usr/bin/python3 -I -S -c`); `[Theory] export_refuses_bad_paths_before_running` (`../x`, `-rf`, `.`, `/etc/passwd` → 400, no run); `[Theory] export_maps_each_exit_code` (44→404, 45, 46, 47, 48 → their titles); `a_short_read_is_changed_not_a_truncated_file` (size line 10, 9 bytes → `Changed`); `export_max_out_of_range_is_refused`; `the_export_cap_is_100_mib` (`SandboxLimits.MaxExportBytes == 104_857_600`; Task 2's `settings_out_of_range_refuse_to_start` pins the same literal on the core side, since neither test project references the other's module).
  Seal (`ExportTests`, real Podman, each with its control):
  - `a_regular_file_in_outputs_is_exported_byte_for_byte` (3 MB with NULs and invalid UTF-8; same SHA-256).
  - `a_link_in_outputs_that_points_outside_is_not_followed` (`outputs/p → /etc/passwd` and `outputs/s → ../secret.txt` → `IsALink`; control: `outputs/ok.txt` beside them exports).
  - `outputs_itself_being_a_link_is_refused` (`outputs → .`; control: a real `outputs/` with the same file).
  - `a_link_in_a_middle_segment_is_refused` (`outputs/sub → ../private`).
  - `a_fifo_is_refused_not_a_hang` (`mkfifo outputs/p` → `NotAFile` within 5 s).
  - `a_file_over_max_is_refused_before_it_is_read` (`max` 1,000, a 1,001-byte file).
  - `a_planted_usercustomize_does_not_run`: write `usercustomize.py` printing `PLANTED` into every `/workspace/.local/lib/python3*/site-packages/`. Control: `python3 -c pass` in that workspace prints `PLANTED`. The export is still byte-exact and does not contain it.
- [ ] **Step 2: Run** `.superpowers/remote-test.sh <worktree> tests/Meshstead.Sandbox.Tests --filter-class "*Export*"` and the API filter → FAIL: no route.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the whole Sandbox suite → PASS (the existing seal and run tests are unchanged). Mutation proofs: remove `O_NOFOLLOW` from the last open → the link test goes red; drop `-I -S` → the usercustomize test goes red; open `outputs` without `O_NOFOLLOW` → the outputs-link test goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(sandbox): export a file from outputs/ without following any link"`

---

### Task 4: The core's export client

**Implementer: Claude**

**Files:**
- Modify: `src/Meshstead.Tools/Sandbox/ISandboxClient.cs`, `SandboxClient.cs` (and its `NoSandboxClient`), `tests/Meshstead.Web.Tests/FakeSandbox.cs`
- Test: `tests/Meshstead.Web.Tests/FakeSandboxTests.cs` (+), `tests/Meshstead.Web.Tests/Api/SandboxClientExportTests.cs` (an HTTP stub, in the style of the existing client tests)

**Interfaces:**
- Consumes: Task 3's route and titles.
- Produces:
  - `sealed class SandboxExport(Stream content, long size, IDisposable owner) : IAsyncDisposable { Stream Content; long Size; }`.
  - `ISandboxClient.ExportAsync(string workspace, string pathInOutputs, long maxBytes, CancellationToken ct) → Task<SandboxExport?>`. It returns null for a 404 whose problem title is `NothingThere`. A 400 throws `SandboxUnavailableException` with the sandbox's title, as reads do. A 404 with no such title (a sandbox from before this route) throws `SandboxUnavailableException(SandboxClient.ExportUnsupported)` = `"The sandbox is older than the core: update it to share files."` The client waits 50 s for headers (`ExportSeconds` + 5) and reads the body with `HttpCompletionOption.ResponseHeadersRead`.
  - `FakeSandbox`: `Dictionary<string, Dictionary<string, byte[]>> Bytes` (workspace → path → bytes, with paths given *with* the `outputs/` prefix), `HashSet<(string, string)> Links`, and `Func<Stream, Stream>? WrapExport` (for a stream that fails or blocks partway). Text in `Files` under `outputs/` also exports, as UTF-8. After `Use(real)`, export goes to the real sandbox.
- [ ] **Step 1: Write the failing tests:** `an_export_streams_the_body_and_its_size`; `nothing_there_is_null`; `a_refusal_carries_the_sandboxs_title_and_never_the_token`; `a_sandbox_without_export_says_it_is_older_than_the_core`; `the_fake_refuses_a_link_and_exports_text_and_bytes`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → PASS.
- [ ] **Step 5: Commit** `git commit -m "feat(tools): the sandbox client can export a file"`

---

### Task 5: `TurnPartAdded`, the `ChatArtifact` projection and its store

**Implementer: Claude** (event-sourced state, the read path; deep review)

**Files:**
- Modify: `src/Meshstead.Core/Rooms/TurnStepEvents.cs`, `src/Meshstead.Web/Program.cs`, `tests/Meshstead.Web.Tests/Architecture/ReadPathTests.cs`
- Create: `src/Meshstead.Core/Artifacts/ChatArtifact.cs`, `ChatArtifactStore.cs`
- Test: `tests/Meshstead.Web.Tests/Api/TurnPartTests.cs`, `tests/Meshstead.Web.Tests/TestData/turn_part_added_v1.json`

**Interfaces:**
- Consumes: `FilePartData` (Task 1).
- Produces:
  - In `Meshstead.Rooms`, verbatim from §1: `sealed record TurnPartAdded(Guid TurnId, int Step, string PartId, string Kind, int KindVersion, string? CallId, string Summary, string DataJson, string Scope, List<string> Tags, List<Guid> SharedWith, bool GuestVisible, DateTimeOffset At) : ITurnStepEvent`. Its doc comment carries the versioning rules of §1 ("Versioning under Marten").
  - `sealed class ChatArtifact`. Fields: `string Id` (= `PartId`), `Guid ThreadId`, `Guid TurnId`, `int Step`, `string? CallId`, `long Seq` (the event's stream version; not named `Version`), `string Title`, `string MediaType`, `long Size`, `string Sha256`, `string Display`, `bool Source`, `string ProvenanceClass`, `string ProvenanceBy`, `string? ProvenanceTool`, `string Summary`, `string DataJson` (verbatim), `string Scope`, `List<string> Tags`, `List<Guid> SharedWith`, `bool GuestVisible`, `DateTimeOffset At`.
  - `sealed partial class ChatArtifactProjection : MultiStreamProjection<ChatArtifact, string>` with `Identity<TurnPartAdded>(e => e.PartId)`. `Evolve` builds the document only for `Kind == "file"` with `KindVersion == 1`, a valid id and a `DataJson` that `FilePartData.TryParse` reads, and only when there is no snapshot yet (a part is never edited). Everything else returns the snapshot unchanged and never throws. `ThreadId` = `e.StreamId`, `Seq` = `e.Version`.
  - `Program.cs`: `opts.Projections.Add(new ChatArtifactProjection(), ProjectionLifecycle.Inline)`; `opts.Schema.For<ChatArtifact>().Index(a => a.ThreadId).Index(a => a.TurnId)`.
  - `sealed class ChatArtifactStore(IQuerySession session)` (scoped), the only code that queries `ChatArtifact`:
    - `Task<ChatArtifact?> ForViewerAsync(Guid threadId, string id, PersonId viewer, CircleSnapshot circle, CancellationToken ct)`: null unless `ArtifactIds.IsValid(id)`, `ThreadId == threadId` and `CanSee`.
    - `Task<IReadOnlyList<ChatArtifact>> ListForViewerAsync(Guid threadId, PersonId viewer, CircleSnapshot circle, CancellationToken ct)`: by `Seq`, oldest first.
    - `Task<(int FilesThisTurn, long ThreadBytes)> UsageAsync(Guid threadId, Guid turnId, CancellationToken ct)`.
    - `static Visibility VisibilityOf(ChatArtifact a)` via `RecordVisibility.From`.
- [ ] **Step 1: Write the failing tests** (`TurnPartTests`, appending events directly to a seeded thread):
  - `a_file_part_projects_a_chat_artifact_with_its_seq_and_visibility`.
  - `a_part_of_another_kind_or_version_projects_nothing` (`card`/1 and `file`/2 → no document).
  - `a_malformed_payload_projects_nothing_and_the_append_still_commits`.
  - `a_second_part_with_the_same_id_does_not_change_the_first`.
  - `a_stored_turn_part_added_payload_from_0_2_still_reads` (§9). This uses the **pasted JSON fixture** `turn_part_added_v1.json`, written by hand in the stored shape and inserted as a raw `mt_events` row, not a round trip. It reads back as `TurnPartAdded` and projects.
  - `the_part_event_is_stored_as_turn_part_added` (the `type` column).
  - `a_part_changes_nothing_about_the_turn_or_its_step_record` (control: the same records compared before and after).
  - `artifact_read_does_not_read_a_chat_artifact` (Ruling 1: the id answers `ArtifactReadTool.NotHere`; control: a spilled result in the same thread reads).
  - `ReadPathTests`: a rule that `ChatArtifact` is read only by `ChatArtifactStore`.
- [ ] **Step 2: Run** → FAIL: the types do not exist.
- [ ] **Step 3: Implement.** Read `marten-projections-multi-stream` first; `TurnStepRecordProjection` is the house pattern.
- [ ] **Step 4: Run** the Web tests → PASS. Mutation proof: drop the `Kind == "file"` check → `a_part_of_another_kind_or_version_projects_nothing` goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(rooms): TurnPartAdded and the chat artifact it projects"`

---

### Task 6: Tool outputs, the handler's checks, and appending the parts

**Implementer: Claude** (the tool boundary, wire compatibility; deep review)

**Files:**
- Modify: `src/Meshstead.Abstractions/Tools/ToolContracts.cs`, `src/Meshstead.Messages/ToolMessages.cs`, `src/Meshstead.Tools/ExecuteToolHandler.cs`, `src/Meshstead.Agent/Turns/ToolReplyHandlers.cs`, `tests/Meshstead.Web.Tests/TestTools.cs` (a test tool that returns a `FileOutput` it wrote through `IArtifactFileStore`)
- Create: `src/Meshstead.Tools/Outputs/ToolOutputChecks.cs`
- Test: `tests/Meshstead.Web.Tests/Api/TurnPartTests.cs` (+), `tests/Meshstead.Web.Tests/Api/ExecuteToolTests.cs` (+)

**Interfaces:**
- Consumes: Tasks 1, 2 and 5.
- Produces:
  - Abstractions: `abstract record ToolOutput;` and `sealed record FileOutput(string ArtifactId, string Title) : ToolOutput;`. `ToolResult` gains `IReadOnlyList<ToolOutput> Outputs { get; init; } = [];`, as an init property so every existing constructor is unchanged.
  - Messages: `sealed record PartOutput(string PartId, string Kind, int KindVersion, string Summary, string DataJson)`. `ToolExecuted` gains a trailing `List<PartOutput>? Parts = null`. Its doc comment says that a message without it reads as no parts.
  - `static class ToolOutputChecks { static Task<(List<PartOutput> Parts, string Notes)> CheckAsync(IReadOnlyList<ToolOutput> outputs, ExecuteTool cmd, ToolDefinition tool, IServiceProvider services, CancellationToken ct); }`. It is used only when the result `Succeeded`. For a result that did not succeed, every `FileOutput`'s bytes are deleted, and no parts are produced. Each `FileOutput` must meet all of these:
    - a valid id, and bytes present for `cmd.ThreadId` (`OpenReadAsync`);
    - a stored size of at most `MaxFileBytes`;
    - at most `MaxFilesPerTurn` file outputs on this one result.

    A passing file is sniffed from its stored bytes (Task 1). Its title is cleaned against the id's file name. Its SHA-256 is computed again from the stored bytes, and provenance is stamped by Ruling 8. It becomes a `PartOutput` with `PartId` = the id, `Kind` "file", `KindVersion` 1, its `Summary()` and its `ToJson()`. A failing one has its bytes deleted and adds the line `The file '{title}' was not shown: {reason}.` to `Notes`. An output of any other type adds `An output of a kind this server doesn't know was not shown.`
  - `ExecuteToolHandler.InvokeAsync`: the notes are appended to the content (a newline before them) **before** the length check, and `Parts` is set on the reply on both the ordinary and the spilled path. Narrowing (`With`) keeps it.
  - Agent `ToolExecutedHandler`: for each `msg.Parts` entry, append a `TurnPartAdded` straight after the `ToolCallCompleted` in the same write. The entry gets `msg.CallId`, the step, the turn, and **`msg.Scope`, `Tags`, `SharedWith` and `GuestVisible`**: a part is never wider than its result. It skips an entry whose `PartId` repeats one earlier in the list, and cuts `Summary` to 500 characters. `ToolReplies.CompleteAsync` gains `IReadOnlyList<TurnPartAdded>? parts = null`, and returns the appended part events with their versions, for Task 8.
- [ ] **Step 1: Write the failing tests:**
  - `a_tools_file_output_becomes_a_part_after_its_completion` (stream order: `ToolCallCompleted`, then `TurnPartAdded`, in one commit; the `ChatArtifact` exists).
  - `a_part_carries_its_results_final_visibility` (a private-read turn: the part's scope and shares equal the narrowed result's, not the tool's own).
  - `a_failed_result_adds_no_part_and_deletes_its_bytes`.
  - `an_output_whose_bytes_are_missing_is_not_shown_and_the_model_is_told`.
  - `eleven_outputs_on_one_result_show_ten`.
  - `the_server_not_the_tool_decides_type_size_hash_and_provenance` (the tool's title says `x.png` over HTML bytes → `text/plain`, `Source`; provenance `supplied`/`tool`, labelled `Fetched by {test tool}`).
  - `a_long_result_with_a_file_keeps_its_part` (the spill path).
  - `a_redelivered_reply_adds_its_parts_once` (the same `ToolExecuted` handled twice → one part).
  - `a_tool_executed_without_parts_reads_as_none` (JSON from before the field, deserialized).
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** Run codegen.
- [ ] **Step 4: Run** the Web suite → PASS: every existing `ExecuteToolTests` and `ArtifactTests` case is unchanged. Mutation proof: take the part's visibility from the tool's own result instead of `msg` → `a_part_carries_its_results_final_visibility` goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(tools): typed tool outputs become turn parts"`

---

### Task 7: `share_file`

**Implementer: Claude** (privacy path)

**Files:**
- Create: `src/Meshstead.Tools/Sandbox/ShareFileTool.cs`
- Modify: `src/Meshstead.Tools/ToolsServices.cs` (registered beside the other sandbox tools; it is never registered without a sandbox)
- Test: `tests/Meshstead.Web.Tests/Api/ShareFileTests.cs`, `tests/Meshstead.Web.Tests/Seal/SandboxEndToEndTests.cs` (+)

**Interfaces:**
- Consumes: Tasks 2, 4, 5 and 6; `Workspaces.For`, `GuestBlockedAsync` and `VisibilityAsync`; `FileRun.TryPath`.
- Produces: `ShareFileTool : ITool`, `Name = "share_file"`, `ToolEffect.Write`, timeout 60 s, and no approval.
  - Schema: `path` (required; description "The file's path, starting outputs/, such as outputs/plot.png.") and `title` (optional; description "What to call it in the chat. Leave it out to use the file's name."). Every other property is ignored.
  - Description: `Shares a file from this conversation's workspace into the chat, where people see it: an image is shown, a text file gets a preview, and anything else can be downloaded. Only files under outputs/ can be shared, so save or move the file there first. Don't link to it or describe where it is: it shows by itself.`
  - The steps, in order:
    1. Parse the arguments, then the path. If the path doesn't start `outputs/`, answer `Only files in outputs/ can be shared. Save the file there first, then share outputs/<name>.`
    2. `GuestBlockedAsync`.
    3. `UsageAsync`: at the turn's limit, answer `This reply has already shared {MaxFilesPerTurn} files, the most one reply may share.`; when `MaxThreadBytes - used ≤ 0`, answer the thread sentence.
    4. `ExportAsync(workspace.Key, <path after outputs/>, min(MaxFileBytes, MaxThreadBytes - used))`.
    5. Store the bytes with `WriteAsync`, under the same max.
    6. A null from either step answers which limit:
       - `The file is larger than {25 MB}, the most one shared file may be.`
       - `This conversation already holds {500 MB} of shared files, the most it may hold.`
       - (the thread sentence when that budget was the smaller), with sizes from `FileSizes.Text`.
    7. `VisibilityAsync` after the copy, then `GuestBlockedAsync` again.
    8. `ToolResult.Ok("Shared as '{title}'. It shows in the chat; don't link it.", visibility) { Outputs = [new FileOutput(id, title)] }`.

    A missing file answers `There is no file at {path}.`. A sandbox refusal or outage answers its message. Any failure after the bytes are stored deletes them.
- [ ] **Step 1: Write the failing tests** (`FakeSandbox`):
  - `a_file_in_outputs_is_shared_and_shows_as_a_part` (answer text exact; one part; the bytes on disk equal the export).
  - `a_file_outside_outputs_is_not_shared` (§9: `notes.txt`, `../outputs/x`; control: the same file under `outputs/` is shared).
  - `a_link_in_outputs_is_not_shared` (the fake's `Links` → the sandbox's `IsALink` text; control: a regular file beside it).
  - `a_shared_file_survives_its_workspace_being_reset` (§9: share, delete it from the fake workspace and undo the turn; `IArtifactFileStore.OpenReadAsync` still returns bytes with the stored SHA-256).
  - `a_file_of_exactly_the_limit_is_shared` / `one_byte_over_the_limit_is_not_and_says_which` (the setting lowered to 1,000 for the test).
  - `the_tenth_file_in_a_reply_is_shared_and_the_eleventh_is_not`.
  - `a_file_that_would_take_the_thread_over_500_mb_is_not_shared` (the thread cap lowered; existing parts seeded).
  - `a_sandbox_failure_mid_copy_shares_nothing` (`WrapExport` throws after 1 KB → failed, and no file or partial on disk).
  - `a_guest_cannot_share_what_they_may_not_use` (`Workspaces.GuestText`).
  - `the_title_argument_is_cleaned_and_defaults_to_the_name`.
  - `SandboxEndToEndTests` (real sandbox): `share_file_through_the_real_sandbox_refuses_a_link_and_shares_a_png`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → PASS. Mutation proof: drop the `outputs/` prefix check → `a_file_outside_outputs_is_not_shared` goes red. The sandbox still refuses, but only the core's check makes `notes.txt` fail, because the export route prefixes `outputs/` itself.
- [ ] **Step 5: Commit** `git commit -m "feat(tools): share_file publishes a file from outputs/"`

---

### Task 8: The hub's `turnPart`

**Implementer: Claude** (privacy path)

**Files:**
- Create: `src/Meshstead.Web/Chat/TurnPartView.cs`
- Modify: `src/Meshstead.Agent/Turns/ITurnNotifier.cs` (+ `NullTurnNotifier`), `ToolReplyHandlers.cs` (notify after the write), `src/Meshstead.Web/Chat/HubTurnNotifier.cs`
- Test: `tests/Meshstead.Web.Tests/Api/HubTests.cs` (+), `tests/Meshstead.Web.Tests/Leak/FileLeakTests.cs` (hub cases)

**Interfaces:**
- Produces:
  - `ITurnNotifier.TurnPart(TurnContext ctx, TurnPartAdded part, long seq)`.
  - `sealed record PartView(string PartId, string Kind, int KindVersion, string? CallId, string Summary, JsonElement Data)` and `sealed record TurnPartView(Guid ThreadId, Guid TurnId, long Seq, DateTimeOffset At, PartView Part)`, with `static TurnPartView From(Guid threadId, TurnPartAdded e, long seq)` and `static TurnPartView From(ChatArtifact a)`. Both produce an equal value for the same part (tested).
  - `HubTurnNotifier.TurnPart` sends `"turnPart"` with a `TurnPartView` only to joined connections whose person is in the room now and passes `CanSee(person, RecordVisibility.From(part…), <circle now>)`.
  - `seq` is the appended event's stream version, read from `w.Stream.Events` after the write (the same value the projection stores as `Seq`). The notice is best-effort (`TurnNotices.NotifyAsync`), after `ToolFinished`.
- [ ] **Step 1: Write the failing tests:** `a_shared_file_is_sent_as_a_turn_part_after_tool_finished`; `a_turn_part_is_sent_only_to_connections_that_may_see_it` (a private-read part in a group room reaches the asker, not the other member; control: a room-scoped part reaches both); `a_member_removed_before_the_part_gets_nothing`; `the_hubs_view_equals_the_projected_documents_view` (`TurnPartView.From(event, seq)` equals `TurnPartView.From(chatArtifact)`, seq included).
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** Run codegen. **Step 4: Run** → PASS. Mutation proof: send with `canSee: null` → the leak case goes red.
- [ ] **Step 5: Commit** `git commit -m "feat(chat): turnPart on the hub, per connection"`

---

### Task 9: The checked fetch route and the thread's file listing

**Implementer: Claude** (privacy path; deep review)

**Files:**
- Create: `src/Meshstead.Web/Chat/FetchArtifact.cs`, `src/Meshstead.Web/Chat/ListFiles.cs`
- Test: `tests/Meshstead.Web.Tests/Api/ArtifactFetchTests.cs`, `tests/Meshstead.Web.Tests/Leak/FileLeakTests.cs`

**Interfaces:**
- Consumes: Tasks 2, 5 and 8.
- Produces:
  - `[WolverineGet("/api/threads/{threadId}/artifacts/{id}")]` returning `IResult`. These four checks come first, and when any fails the route answers 404 (`TypedResults.NotFound()`, the same empty body every time):
    - the caller is loaded (`LoadCallerAsync`);
    - `MemberThreadAsync` passes (they are in the room now);
    - `ChatArtifactStore.ForViewerAsync` with the circle snapshot as it is now;
    - `OpenReadAsync`. Missing bytes log the thread and artifact ids only.

    Then 200, with `Content-Length`, and with `Content-Type` = the stored type for the four image types, `text/plain; charset=utf-8` when `Display` is `Text` (JSON and source included), and `application/octet-stream` otherwise. The headers are exactly:
    - `X-Content-Type-Options: nosniff`
    - `Cache-Control: private, no-store`
    - `Cross-Origin-Resource-Policy: same-origin`
    - `Content-Security-Policy: sandbox; default-src 'none'`
    - for anything not one of the four image types, `Content-Disposition` built with `ContentDispositionHeaderValue { DispositionType = "attachment", FileNameStar = title }`; for images, no `Content-Disposition` at all.
  - `[WolverineGet("/api/threads/{threadId}/files")]` → `IReadOnlyList<TurnPartView>?`: null (404) unless a member; otherwise `ListForViewerAsync` mapped with `TurnPartView.From`.
- [ ] **Step 1: Write the failing tests.**
  `ArtifactFetchTests`:
  - `a_png_is_served_inline_with_exactly_the_listed_headers` (every value compared exactly; no `Content-Disposition`).
  - `[Theory] everything_else_is_an_attachment` (text, JSON, octet).
  - `an_svg_is_served_as_a_text_attachment`.
  - `a_title_with_a_newline_cannot_add_a_header` (no `Set-Cookie`, and there is one `Content-Disposition`).
  - `the_listing_is_oldest_first_with_seq`.
  - `missing_bytes_are_a_404_and_are_logged_by_id_only`.

  `FileLeakTests`, each with its control:
  - `a_removed_member_cannot_fetch_a_rooms_file` (§8, §9; control: the same request a moment before, 200).
  - `an_artifact_id_from_another_thread_fetches_nothing` (§9; control: its own thread serves it).
  - `a_file_from_a_private_workspace_never_appears_in_a_group_room` (§9: shared in the owner's private chat; the group thread's fetch with that id, its listing and its hub all show nothing; control: the private chat serves it).
  - `a_tag_rule_added_later_hides_a_rooms_file` (§8: a room workspace tainted `work`, then a rule hiding `work` from a member → 404 from then on; control: 200 before the rule).
  - `a_person_added_later_may_fetch_when_the_rule_passes_now` (§8, "joined later").
  - `a_guest_added_later_sees_no_file_from_a_workspace_written_without_a_guest` (a room-scoped part marked `WrittenWithoutGuest`: 404 on fetch, not listed, not sent live; controls: the member gets it, and with the org option on the guest does). Final fix wave: replaced `a_guest_added_later_cannot_fetch_what_is_not_guest_visible`, which seeded an org-scoped part `share_file` never produces.
  - `every_refusal_is_the_same_404` (the not-a-member, wrong-thread, missing-id, hidden and malformed-id bodies and headers are identical).
  - `the_listing_shows_only_what_the_viewer_may_see`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** Run codegen.
- [ ] **Step 4: Run** the whole Web suite → PASS (`LayoutTests` sees one endpoint per file). Mutation proofs: drop the `ThreadId == threadId` check → the other-thread test goes red; read the circle from a cached snapshot taken at share time → the removed-member and tag-rule tests go red.
- [ ] **Step 5: Commit** `git commit -m "feat(chat): checked artifact fetch and the thread's file listing"`

---

### Task 10: The client's parts: types, API and store

**Implementer: Pi**

**Files:**
- Modify: `web/src/features/chat/types.ts`, `api.ts`, `store.ts`, `lib/grouping.ts`
- Test: `web/tests/chatStore.spec.ts` (+), `web/tests/grouping.spec.ts` (+)

**Interfaces:**
- Consumes: Tasks 8 and 9 (the JSON is camelCase).
- Produces:
  - `types.ts`:
    - `FileProvenance = { class: string; by: string; tool: string | null; label: string }`
    - `FilePartData = { artifactId: string; title: string; mediaType: string; size: number; sha256: string; display: 'image' | 'text' | 'download'; source: boolean; provenance: FileProvenance }`
    - `TurnPart = { threadId: string; turnId: string; seq: number; at: string; part: { partId: string; kind: string; kindVersion: number; callId: string | null; summary: string; data: unknown } }`
    - `TimelineItem` gains `| { kind: 'files'; key: string; turnId: string; parts: TurnPart[] }`.
  - `api.ts`: `listFiles(threadId)` → `TurnPart[]`; `artifactUrl(threadId: string, artifactId: string)` → `` `/api/threads/${threadId}/artifacts/${artifactId}` ``.
  - `store.ts`:
    - `parts` is a ref of `Record<turnId, TurnPart[]>`, deduplicated by `partId` and sorted by `seq`.
    - `onTurnPart(e)` is registered as the hub's `turnPart` handler and ignores other threads.
    - `openThread` loads `listFiles` with the messages and clears parts on a thread switch; a reconnect reloads them.
    - In `timeline`, a turn's `files` item sits straight after that turn's last `message` item. With none, it sits after its `typing` item; with neither, after its `failed` item; otherwise at the end.
  - `grouping.ts`: a `files` row neither starts nor breaks an agent's message group.
- [ ] **Step 1: Write the failing tests:** `a_turn_part_lands_under_its_answer`; `a_part_before_the_answer_moves_under_it_when_the_answer_arrives`; `a_repeated_part_is_kept_once_and_parts_sort_by_seq`; `a_part_for_another_thread_is_ignored`; `opening_a_thread_loads_its_files`; grouping: `a_files_row_keeps_the_agents_group_together`.
- [ ] **Step 2: Run** `cd web && pnpm test` → FAIL. **Step 3: Implement.** **Step 4: Run** → exit 0.
- [ ] **Step 5: Commit** `git commit -m "feat(web): turn parts in the chat store"`

---

### Task 11: Drawing files, and the image viewer's title, provenance and Download

**Implementer: Pi**

**Files:**
- Create: `web/src/features/chat/components/TurnFiles.vue`, `FileTextPreview.vue`
- Modify: `web/src/features/chat/components/ImageViewer.vue`, `Conversation.vue`
- Test: `web/tests/TurnFiles.spec.ts`, `web/tests/ImageViewer.spec.ts`

**Interfaces:**
- Consumes: Task 10.
- Produces:
  - `TurnFiles` (props `threadId: string`, `parts: TurnPart[]`). For each part with `kind === 'file' && kindVersion === 1`:
    - `display: 'image'` → a button holding `<img :src="artifactUrl(...)" :alt="title" referrerpolicy="no-referrer" loading="lazy">` (max height 20rem) that opens `ImageViewer`, with the provenance label under it.
    - `'text'` → `FileTextPreview`.
    - `'download'` → a row with the title, `FileSizes`-style size text (port of Task 1's rule), the label and a Download link.

    Any other kind or version draws `part.summary` as text (the §1 fallback). Every string is drawn with text interpolation, never `v-html`.
  - `FileTextPreview` (props `url`, `title`, `label`) fetches with `fetch(url, { credentials: 'same-origin' })`. It shows the first 40 lines in a `<pre>` with "Show all" (no limit beyond the server's 2 MiB), the title, the label and Download. A failed fetch shows `Couldn't load this file.`
  - `ImageViewer` gains the optional props `title?: string`, `label?: string` and `downloadUrl?: string`. With `title`, the header shows it instead of `alt`. With `label`, the description shows the label instead of "From {host}". With `downloadUrl`, a Download button (`<a :href :download="title">`, `aria-label="Download"`) sits beside "Open in new tab". Without the new props, it behaves exactly as today (existing message images).
  - Download everywhere is `<a :href="artifactUrl(...)" :download="title">Download</a>`.
  - `Conversation.vue` renders `TurnFiles` for a `files` row.
- [ ] **Step 1: Write the failing tests:**
  - `an_image_part_shows_inline_and_opens_the_viewer_with_title_label_and_download`.
  - `a_text_part_previews_forty_lines_and_shows_all_on_request`.
  - `a_download_part_is_a_row_with_name_size_label_and_download`.
  - `an_unknown_kind_draws_its_summary`.
  - `a_title_with_markup_is_drawn_as_text` (`<img src=x onerror=…>` appears as text, and there is no extra `img`).
  - `the_viewer_without_new_props_is_unchanged`.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement** with the existing shadcn-vue `Button`, `Card` and `Dialog`. Load the `vue-best-practices` and `shadcn-vue` skills first. **Step 4: Run** `pnpm test`, then `pnpm build` → exit 0.
- [ ] **Step 5: Commit** `git commit -m "feat(web): shared files under the answer, and the viewer's Download"`

---

### Task 12: Backup and the README

**Implementer: Pi**

**Files:**
- Modify: `deploy/backup.sh`, `README.md`

**Interfaces:**
- Produces:
  - `backup.sh` writes a third file each day, `meshstead-artifacts-<date>.tar.gz`. It runs from the same one-off container as the key ring, but with `--entrypoint sh` and `-c 'mkdir -p /data/artifacts && tar -C /data -czf - artifacts'`, through the same `.partial` then `mv` pattern. The 14-day `find` also matches `meshstead-artifacts-*.tar.gz`, and the off-box `rsync` copies it.
  - README, under "Upgrades apply database changes…":
    - `backup.sh` now writes three files;
    - shared files live in the data volume at `/data/artifacts`, and are restored by unpacking that archive into `/data`;
    - `Meshstead:Artifacts:MaxFileBytes`, `MaxFilesPerTurn` and `MaxThreadBytes` are settings, with their defaults.
  - README, a new note **"Upgrading to the version with shared files"**: deploy the sandbox with or before the core (an older sandbox answers `share_file` with "The sandbox is older than the core: update it to share files."); give an agent `share_file` in its tools to use it; nothing else is needed (no new volume, no new setting).
  - README, "The sandbox" section: one line saying that export runs inside the workspace container and follows no links.
- [ ] **Step 1:** Run `bash -n deploy/backup.sh` and `shellcheck deploy/backup.sh` (if installed) → clean before the change, to record the baseline.
- [ ] **Step 2: Edit both files.**
- [ ] **Step 3:** Run `bash -n deploy/backup.sh` → exit 0. Then run on the preview host as the deploy user: `MESHSTEAD_BACKUP_DIR=$(mktemp -d) ./deploy/backup.sh` → three files written, and `tar -tzf` of the artifacts archive lists `artifacts/`. Report the output; never print the dump's contents.
- [ ] **Step 4: Commit** `git commit -m "docs, deploy: back up shared files; upgrade note for share_file"`

---

## Spec coverage (self-review)

| Spec | Task |
|---|---|
| §1 `TurnPartAdded` envelope, same transaction, stream order | 5, 6 |
| §1 `ToolResult.Outputs`, `FileOutput`, the handler's checks, the sentence to the model, `ToolExecuted` list, part never wider | 6 |
| §1 versioning: `turn_part_added`, `DataJson` string, `ToolExecuted` v1 optional field, the `turnPart` message, summary fallback | 5, 6, 8, 11 |
| §2 `share_file` only, no auto-capture, `outputs/` | 7 |
| §2 export with no link followed, refuses folders and links | 3, 4 |
| §2 bytes copied; reset never breaks an old message | 2, 7 |
| §2 artifact store: random 128-bit id, thread, size, SHA-256, sniffed type, provenance, visibility; `artifacts/<thread>/<id>` | 1, 2, 5 |
| §2 backup adds the folder | 12 |
| §2 visibility from `Workspaces.VisibilityAsync`; a private workspace's file can't reach a group room | 7, 9 |
| §2 limits as settings, the call fails and says which | 2, 7 |
| §2 media type from bytes; inline/preview/download thresholds; HTML and SVG source as text | 1, 9, 11 |
| §2 checked fetch: cookie, room now, `CanSee` now; exact headers | 9 |
| §2 one thread per artifact | 5, 9 |
| §2 viewer with title, provenance and Download | 11 |
| §2 placement under the answer; "don't link it" | 7, 10, 11 |
| §2 provenance table (`supplied` by `workspace`, by `tool`) | 1, 6 |
| §2 text-only channel = summary | 1 (the summary text; no channel exists yet) |
| §8 file/image row; tags added later; joined later | 8, 9 |
| §9 the seven file rows | 3, 5, 7, 9 |
| "Still open" 5 and 6 | Rulings 5, 6 |

§9's front-end row "a remote image is never fetched (control: this thread's artifact is)" belongs to §6's renderer rules and is left to that plan.
