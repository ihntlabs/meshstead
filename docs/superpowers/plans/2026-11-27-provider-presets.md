# Provider Presets Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Adding a provider starts from a list of common providers that fills in the name and address; changing an agent's provider stops carrying over a model the new provider doesn't have.

**Architecture:** Presets are a static list in the web app; every preset saves as today's `openai-compatible` provider (name, base URL, key). One small server change: adding a provider can say it means a new one (`create: true`), and the server refuses it under the org lock if the name exists, so Add can never silently replace a provider. The agent form clears or restores the model when the person picks another provider.

**Tech Stack:** Vue 3 `<script setup>`, the shared shadcn-vue `Select`, vitest + Vue Test Utils.

**Spec:** this conversation with Jeff, 2026-11-27 (no spec file). Agreed:
- A drop-down of common providers that pre-populates the URL, and "Other OpenAI-compatible endpoint" for a raw endpoint (Jeff).
- The ChatGPT account is one of the choices (my proposal, not objected to).
- The name field says what a valid name is; a ChatGPT account's name is pre-filled `chatgpt` (my proposal; Jeff: "Go").
- Changing an agent's provider clears its model; switching back to the saved provider restores the saved model (my proposal; Jeff: "Go").
- Anthropic is left out (its OpenAI-compatible layer drops reasoning and some tool behaviour).

## Global Constraints

- No schema change. `PUT /api/admin/providers/{name}` gains one optional body field, `create` (default false); every other caller is unchanged.
- Name rule, as the server says it: "A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes." (pattern `[a-z][a-z0-9\-]{1,31}`).
- The server requires a key of at least 8 characters for a new provider, local ones included.
- Name the feature by what it does; no household names in copy or tests.

## Preset list (exact values)

| id (and default name) | label | base URL | group |
|---|---|---|---|
| `openai` | OpenAI | `https://api.openai.com/v1` | hosted |
| `openrouter` | OpenRouter | `https://openrouter.ai/api/v1` | hosted |
| `deepseek` | DeepSeek | `https://api.deepseek.com/v1` | hosted |
| `groq` | Groq | `https://api.groq.com/openai/v1` | hosted |
| `mistral` | Mistral | `https://api.mistral.ai/v1` | hosted |
| `gemini` | Google Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | hosted |
| `xai` | xAI | `https://api.x.ai/v1` | hosted |
| `ollama` | Ollama | `http://localhost:11434/v1` | local |
| `lmstudio` | LM Studio | `http://localhost:1234/v1` | local |
| `chatgpt` | ChatGPT account (sign in) | — | account |
| `other` | Other OpenAI-compatible endpoint | — (typed) | other |

Local note (exact copy): "If Meshstead runs in a container, `localhost` is Meshstead itself: use the address of the machine running it, for example `http://192.168.1.20:11434/v1`, and make sure the server listens on that address. A key is required here: if the server doesn't check keys, any 8 or more characters will do."

Name hint (exact copy, under every Name field of a new provider): "Lowercase letters, digits and dashes, starting with a letter."

Name taken (exact copy): "A provider named {name} already exists. Choose another name, or open it above."

## Codex review (2026-11-27) and rulings

1. Late list turns Add into an overwrite (High): taken. Add sends `create: true`; the server refuses an existing name under the org lock (409); Add is also disabled until the list has loaded.
2. A typed key carried to another preset's address (High): taken. Changing preset clears the draft key.
3. The agent watcher would erase a model typed during the first load (Medium): taken. Clear/restore runs in the Provider select's `@update:modelValue` handler, not the watcher. Not taken: ignoring an earlier A response after A → B → A, because it is the same provider's list.
4. A pending sign-in taken over by another draft (Medium): taken. Kind and Name are disabled while a sign-in starts or waits; choosing another provider chip or New provider cancels it first.
5. Mistral at `/openai/v1` (Medium): not taken. Mistral's own API is OpenAI-format at `https://api.mistral.ai/v1` (`/v1/chat/completions`, `/v1/models`), which is what both chat and model discovery need. Cost if wrong: a Mistral provider fails until its address is edited.
6. Unscoped `SelectRoot` lookups (Medium): taken. Tests find the Select inside its field (by the trigger's id), and the disabled ChatGPT item is checked on the item.
7. Agent test expectations (Medium): taken. Restore test types a model on the other provider first and asserts the save bar is gone; the two create tests fill a model.
8. Local note too absolute (Medium): taken, reworded above.
9. Configured names case-insensitive; `echo` mislabelled (Low): taken. The name-taken check ignores case; the header label uses `kind` first.
10. A name typed under Other is overwritten (Low): taken. The name is replaced only when it equals the previous preset's generated name ('' for Other), so a typed name always survives.

## Review Focus

1. A preset's default name is already used (e.g. a second `deepseek`): today a new-form PUT to an existing name silently replaces that provider's address and key. Expect: Add is disabled with the name-taken line.
2. A person types a name, then changes the preset: their name must survive (only a name still equal to the previous preset's default is replaced).
3. Opening an agent whose saved model the provider doesn't list: the model is not cleared just by opening it (the existing "doesn't offer" note still shows).
4. Provider changed and changed back before saving: the saved model returns; the form is no longer dirty.
5. The ChatGPT choice when the org already has one: disabled, as the radio is today.

---

### Task 0: Add never replaces a provider (server)

**Files:**
- Modify: `src/Meshstead.Web/Admin/PutProvider.cs`
- Test: `tests/Meshstead.Web.Tests/Api/ProviderKeyTests.cs`

**Interfaces:**
- Produces: `PutProvider(string Kind, string? BaseUrl, string? ApiKey, bool Create = false)`; with `Create` and an existing stored name → 409, title `A provider named {name} already exists.`

- [ ] **Step 1: Failing test** `Create_refuses_an_existing_name`: PUT `deepseek` (as the existing tests do), then PUT `deepseek` again with `create: true` and another URL and key → 409 with that title, and the stored provider's URL and key are unchanged (read back through `provider-settings`: `baseUrl` and `keyLast4`). Without `create` the second PUT still updates (one assertion).
- [ ] **Step 2:** `dotnet test tests/Meshstead.Web.Tests --filter "FullyQualifiedName~ProviderKeyTests"` → the new test FAILS (204).
- [ ] **Step 3:** In `Put`, after the `existing` load under the lock: `if (cmd.Create && existing is not null) return Results.Problem(statusCode: 409, title: ...)`. Keep `ToString` key-free.
- [ ] **Step 4:** Same command → PASS. Add `create?: boolean` to `saveProvider`'s input in `web/src/features/admin/api.ts`.
- [ ] **Step 5:** Commit `feat: adding a provider never replaces one`.

### Task 1: Presets on the Providers page

**Files:**
- Create: `web/src/features/admin/providerPresets.ts`
- Modify: `web/src/features/admin/pages/ProvidersPage.vue`
- Test: `web/tests/ProvidersPage.spec.ts`

**Interfaces:**
- Produces: `export type ProviderPreset = { id: string; label: string; baseUrl: string | null; group: 'hosted' | 'local' | 'account' | 'other' }`, `export const providerPresets: ProviderPreset[]` (the table above, in order), `export function presetFor(baseUrl: string | null): ProviderPreset | null` (exact match after trimming a trailing `/`).

- [ ] **Step 1: Write the failing tests** in `ProvidersPage.spec.ts`. The kind is chosen through the shared `Select`; tests pick a value with `wrapper.findComponent({ name: 'SelectRoot' }).vm.$emit('update:modelValue', id)` (check the component name in `web/src/shared/ui/select` when writing; use whatever the Kind select resolves to).

```ts
it('a_preset_fills_the_name_and_address', async () => {
  const { wrapper } = await mountPage([])
  await pickKind(wrapper, 'openrouter')
  expect(input(wrapper, 'provider-name').value).toBe('openrouter')
  expect(input(wrapper, 'provider-base-url').value).toBe('https://openrouter.ai/api/v1')
})

it('a_typed_name_survives_a_change_of_preset', async () => {
  const { wrapper } = await mountPage([])
  await pickKind(wrapper, 'openrouter')
  await wrapper.get('input#provider-name').setValue('router')
  await pickKind(wrapper, 'groq')
  expect(input(wrapper, 'provider-name').value).toBe('router')
  expect(input(wrapper, 'provider-base-url').value).toBe('https://api.groq.com/openai/v1')
})

it('a_name_already_used_cannot_be_added', async () => {
  const { wrapper, fetchMock } = await mountPage([stored]) // stored is named deepseek
  await wrapper.findAll('button').find((b) => b.text().includes('New provider'))!.trigger('click')
  await pickKind(wrapper, 'deepseek')
  expect(wrapper.text()).toContain('A provider named deepseek already exists.')
  expect(wrapper.findAll('button').find((b) => b.text() === 'Add provider')!.attributes('disabled')).toBeDefined()
  await wrapper.get('form').trigger('submit')
  expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'PUT')).toBe(false)
})

it('a_local_preset_says_localhost_is_meshstead', async () => {
  const { wrapper } = await mountPage([])
  await pickKind(wrapper, 'ollama')
  expect(wrapper.text()).toContain('so localhost is Meshstead itself')
})

it('changing_preset_clears_a_typed_key', async () => {
  const { wrapper } = await mountPage([])
  await pickKind(wrapper, 'openai')
  await wrapper.get('input#provider-key').setValue('sk-for-openai')
  await pickKind(wrapper, 'openrouter')
  expect(input(wrapper, 'provider-key').value).toBe('')
})

it('add_says_it_means_a_new_provider', async () => {
  // pick openrouter, type a key, submit: the PUT body has create: true
})

it('other_leaves_the_address_to_type', async () => {
  const { wrapper } = await mountPage([])
  await pickKind(wrapper, 'openai')
  await pickKind(wrapper, 'other')
  expect(input(wrapper, 'provider-base-url').value).toBe('')
  expect(input(wrapper, 'provider-name').value).toBe('')
})
```

Update `signs in with a device code`: pick `chatgpt` through `pickKind` instead of the radio, drop the `setValue('chatgpt')` on the name, and assert the name is pre-filled `chatgpt`.

- [ ] **Step 2: Run them to see them fail**

Run: `cd web && pnpm vitest run tests/ProvidersPage.spec.ts`
Expected: the five new tests and the edited sign-in test FAIL (no Kind select); the other seven pass.

- [ ] **Step 3: Implement**

- `providerPresets.ts` with the table, `presetFor`.
- In `ProvidersPage.vue`, replace the `kind` radio with `preset = ref<string>('other')` and a `Select` (id `provider-kind`, label "Kind") grouped Hosted / On your own machine / Account / Other. `isChatGpt` for a new provider becomes `preset.value === 'chatgpt'`. The ChatGPT item is disabled when `hasChatGpt` (keep the "already has a ChatGPT account" line).
- A watcher on `preset` (new providers only): the name is replaced by the new preset's generated name (its id; `''` for `other`) only when the current name equals the previous preset's generated name; the base URL is set to the new preset's URL (`''` for `other` and `chatgpt`); the draft key is cleared.
- While a sign-in starts or waits, Kind and Name are disabled; `select()` and `selectNew()` cancel a pending sign-in first (`cancelSignIn()`).
- Add sends `create: true`; Add and Sign in are disabled until the list has loaded (`list.data.value` set).
- `selectNew()` resets `preset` to `other`.
- `nameTaken = isNew && providers.some(p => p.name.toLowerCase() === form.name.trim().toLowerCase())`: shows the name-taken line under the Name field, disables "Add provider" and "Sign in with ChatGPT", and `submit()`/`signIn()` return early on it.
- The name hint under both Name fields when `isNew`.
- The local note under the Address field when the chosen preset's group is `local`.
- An existing provider's card header shows a muted line under the title: "ChatGPT account" for that kind, else `presetFor(baseUrl)?.label` for `openai-compatible`, else "OpenAI-compatible endpoint" for `openai-compatible`, else the kind as given (e.g. `echo`).

- [ ] **Step 4: Run the tests to see them pass**

Run: `cd web && pnpm vitest run tests/ProvidersPage.spec.ts`
Expected: all PASS.

- [ ] **Step 5: Type-check and commit**

Run: `cd web && pnpm vue-tsc --noEmit` (or the repo's `typecheck` script). Expected: no errors.

```bash
git add web/src/features/admin/providerPresets.ts web/src/features/admin/pages/ProvidersPage.vue web/tests/ProvidersPage.spec.ts
git commit -m "feat: common providers fill in the name and address"
```

### Task 2: An agent's model follows its provider

**Files:**
- Modify: `web/src/features/admin/pages/AgentsPage.vue` (the `form.value.provider` watcher, `save()`, the Save button's `:disabled`)
- Test: `web/tests/AgentsPage.spec.ts`

**Interfaces:**
- Consumes: nothing from Task 1.

- [ ] **Step 1: Write the failing tests** (the provider list stubs a second provider, `openrouter`, with its own `/models` route; the provider is changed through the Provider `Select` the same way as Task 1):

```ts
it('changing_the_provider_clears_the_model', async () => {
  // carlos: deepseek / deepseek-v4.1-flash
  await pickProvider(wrapper, 'openrouter')
  expect(form model).toBe('')          // read through the model Select's modelValue or the typed input
  expect(save button disabled).toBe(true)
})

it('changing_back_restores_the_saved_model', async () => {
  await pickProvider(wrapper, 'openrouter')
  await pickProvider(wrapper, 'deepseek')
  // type or pick a model on openrouter first, then switch back
  expect(form model).toBe('deepseek-v4.1-flash')
  expect(wrapper.find('[data-save-bar]').exists()).toBe(false) // clean again
})
```

The existing `offers_the_providers_models_and_flags_one_it_does_not_offer` stays as is: it pins that opening an agent keeps a model its provider doesn't list.

- [ ] **Step 2: Run them to see them fail**

Run: `cd web && pnpm vitest run tests/AgentsPage.spec.ts`
Expected: the two new tests FAIL (the model is kept); the rest pass.

- [ ] **Step 3: Implement**

On the Provider `Select`, replace `v-model` with `:model-value="form.provider"` and `@update:model-value="chooseProvider"`; `chooseProvider(p)` sets `form.provider = p` and `form.model = p === baseline.provider ? baseline.model : ''`. The watcher keeps only fetching models. Opening an agent and the first-load default don't go through the handler, so they never touch the model. In the two existing create tests, fill the model before submitting. Add `|| !form.value.model.trim()` to the guard in `save()` and to the Save button's `:disabled`.

- [ ] **Step 4: Run the tests to see them pass**

Run: `cd web && pnpm vitest run tests/AgentsPage.spec.ts`
Expected: all PASS.

- [ ] **Step 5: Whole Vue suite, type-check, commit**

Run: `cd web && pnpm vitest run` and the type-check. Expected: all pass (run on APPSVR2 if the laptop is loaded).

```bash
git add web/src/features/admin/pages/AgentsPage.vue web/tests/AgentsPage.spec.ts docs/superpowers/plans/2026-11-27-provider-presets.md
git commit -m "feat: changing an agent's provider clears a model it may not have"
```

## Final review (Codex, branch diff) and rulings

1. A "new" ChatGPT sign-in from a stale tab replaced the existing account (Important): fixed. The page sends `?create=true` for a new provider and the start endpoint answers 409 for an existing name. Test `A_new_sign_in_refuses_an_existing_account` RED→GREEN.
2. Switching drafts during a sign-in (Important): fixed. Provider chips and New provider are disabled while a sign-in starts or waits, and a check that answers after a cancel is ignored. Test `a_new_chatgpt_sign_in_says_it_means_a_new_one` (the New provider assertion) RED→GREEN.
3. Editing the address keeps a typed key (Important): not taken. The person typed both the key and the address on purpose; clearing the key on every address keystroke would punish fixing a typo. Changing preset still clears it. Cost if wrong: a key typed for one address is saved with another the same person typed.
4. A cached list broke the page on a return visit (Important, really Critical: the page threw): fixed by setting the first-load watcher up after the sign-in state. Test `opens_from_a_cached_list` RED→GREEN.
5. Picking the same option again discarded edits (Important): fixed on both pages. Tests `picking_the_same_kind_again_keeps_what_was_typed`, `picking_the_same_provider_again_keeps_the_typed_model` RED→GREEN.
6. Minor (deferred): the create-only test is sequential; it would not catch the existence check moving outside the org lock.
