<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { useExternalMemory } from '../composables/useExternalMemory'
import ExternalMemoryBankMappings from './ExternalMemoryBankMappings.vue'
import HindsightConfigForm from './HindsightConfigForm.vue'

const {
  setting, view, providerKind, baseUrl, bankPrefix, apiKey, mode, timeoutSeconds,
  isolatePrivateByAgent, bankMappings, mcpServerSlug, mcpRecallTool, mcpRecallQueryArg,
  mcpRetainTool, mcpRetainTextArg, mcpScopeArg, mcpForgetTool, mcpForgetIdArg, mcpServers, selectedMcpServer, mcpTools,
  people, rooms, groups, agents, computedBanks, banksPending, keyPlaceholder, refusal,
  testResult, busy, testing, loadError, clearFeedback, onSelectMcpServer,
  onSelectRecallTool, onSelectRetainTool, onSelectForgetTool, addMapping, removeMapping, submit, runTest, runRemove,
} = useExternalMemory()

const expanded = ref(false)
const confirmingRemove = ref(false)
const pendingAction = ref<'save' | 'remove' | null>(null)
const isEnabled = computed(() => Boolean(view.value && view.value.providerKind !== 'None'))

const summaryLine = computed(() => {
  const v = view.value
  if (!v || v.providerKind === 'None') return 'Built-in Postgres/pgvector memory only. Optionally connect Hindsight or an MCP memory plugin.'
  const modeLabel = v.mode === 'ReplaceRecall' ? 'Replace recall' : 'Augment'
  if (v.providerKind === 'Hindsight') return ['Hindsight', v.baseUrl, modeLabel].filter(Boolean).join(' · ')
  return [
    'MCP',
    v.mcpServerSlug,
    v.mcpRecallTool ? `Recall: ${v.mcpRecallTool}` : null,
    modeLabel,
    v.supportsForget === false ? 'Deletions stay local' : null,
  ].filter(Boolean).join(' · ')
})

function toggleExpanded() {
  clearFeedback()
  expanded.value = !expanded.value
}
function cancelEdit() {
  clearFeedback()
  expanded.value = false
}
function handleSubmit() {
  pendingAction.value = 'save'
  submit()
}
function handleConfirmRemove() {
  pendingAction.value = 'remove'
  runRemove()
}

watch(() => setting.dataUpdatedAt.value, () => {
  if (!pendingAction.value) return
  if (pendingAction.value === 'remove') { confirmingRemove.value = false; expanded.value = false }
  else if (pendingAction.value === 'save' && !refusal.value) expanded.value = false
  pendingAction.value = null
})
watch(busy, (isBusy, wasBusy) => {
  if (wasBusy && !isBusy && pendingAction.value && refusal.value) pendingAction.value = null
})
</script>

<template>
  <Card data-capability-card="external-memory">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>External memory provider</CardTitle>
          <Badge v-if="view" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>{{ summaryLine }}</CardDescription>
      </div>
      <div v-if="view && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button v-if="isEnabled" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11 text-destructive hover:bg-destructive/10" :disabled="busy" @click="confirmingRemove = true">Remove</Button>
        <Button type="button" :variant="expanded ? 'secondary' : 'outline'" size="sm" data-capability-configure class="pointer-coarse:min-h-11" :aria-expanded="expanded" :disabled="busy" @click="toggleExpanded">
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="loadError || setting.isPending.value || expanded" :class="expanded && !loadError && !setting.isPending.value ? 'border-t pt-5' : undefined">
      <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="handleSubmit">
        <FieldGroup>
          <Field>
            <FieldLabel for="ext-memory-provider">Provider</FieldLabel>
            <Select v-model="providerKind" @update:model-value="clearFeedback">
              <SelectTrigger id="ext-memory-provider" class="w-full"><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="None">Off (built-in memory only)</SelectItem>
                  <SelectItem value="Hindsight">Hindsight (native)</SelectItem>
                  <SelectItem value="Mcp">MCP server (plugin hook)</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription>
              To let agents call a memory store on demand, install an MCP memory server under
              <router-link to="/admin/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Bots → Plugins &amp; MCP</router-link>.
            </FieldDescription>
          </Field>

          <template v-if="providerKind !== 'None'">
            <HindsightConfigForm
              v-if="providerKind === 'Hindsight'"
              v-model:base-url="baseUrl"
              v-model:api-key="apiKey"
              :key-placeholder="keyPlaceholder"
              :api-key-set="view?.apiKeySet"
              @change="clearFeedback"
            />

            <template v-if="providerKind === 'Mcp'">
              <Field>
                <FieldLabel for="ext-memory-mcp-server">MCP server</FieldLabel>
                <p v-if="mcpServers.length === 0" class="text-sm text-muted-foreground">
                  No MCP servers configured yet. Add one under
                  <router-link to="/admin/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Bots → Plugins &amp; MCP</router-link> first.
                </p>
                <Select v-else :model-value="mcpServerSlug" @update:model-value="(v) => onSelectMcpServer(String(v))">
                  <SelectTrigger id="ext-memory-mcp-server" class="w-full"><SelectValue placeholder="Choose an MCP server" /></SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem v-for="s in mcpServers" :key="s.slug" :value="s.slug">{{ s.name }} ({{ s.slug }})</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <div v-if="selectedMcpServer" class="grid gap-4 sm:grid-cols-2">
                <Field>
                  <FieldLabel for="ext-memory-mcp-recall-tool">Recall tool</FieldLabel>
                  <Select :model-value="mcpRecallTool" @update:model-value="(v) => onSelectRecallTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-recall-tool" class="w-full"><SelectValue placeholder="Choose recall tool" /></SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">{{ t.remoteName }}</SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>
                <Field>
                  <FieldLabel for="ext-memory-mcp-retain-tool">Retain tool (optional)</FieldLabel>
                  <Select :model-value="mcpRetainTool" @update:model-value="(v) => onSelectRetainTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-retain-tool" class="w-full"><SelectValue placeholder="None (read-only)" /></SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem value="__none__">None (read-only recall)</SelectItem>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">{{ t.remoteName }}</SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>
                <Field class="sm:col-span-2">
                  <FieldLabel for="ext-memory-mcp-forget-tool">Forget tool (optional)</FieldLabel>
                  <Select :model-value="mcpForgetTool" @update:model-value="(v) => onSelectForgetTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-forget-tool" class="w-full"><SelectValue placeholder="None (deletions stay local)" /></SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem value="__none__">None (deletions stay local)</SelectItem>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">{{ t.remoteName }}</SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>
              </div>
              <p
                v-if="selectedMcpServer && mcpForgetTool === '__none__'"
                data-forget-unsupported-notice
                class="rounded-lg border border-status-warning/40 bg-status-warning/10 px-3.5 py-2.5 text-xs text-foreground"
              >
                No forget tool is configured. Memories forgotten in Meshstead (or erased with a thread or room) will not be deleted from this external provider.
              </p>
            </template>

            <Field>
              <FieldLabel for="ext-memory-mode">Recall mode</FieldLabel>
              <Select v-model="mode" @update:model-value="clearFeedback">
                <SelectTrigger id="ext-memory-mode" class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectGroup>
                    <SelectItem value="Augment">Augment (combine with built-in)</SelectItem>
                    <SelectItem value="ReplaceRecall">Replace recall (fallback on error)</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
            </Field>

            <details data-advanced-tool-mapping class="rounded-xl border border-border/80 bg-muted/20 px-4 py-3">
              <summary class="cursor-pointer select-none text-sm font-medium text-foreground">Advanced tool mapping</summary>
              <div class="mt-4 space-y-4">
                <div v-if="providerKind === 'Mcp' && selectedMcpServer" class="grid gap-4 sm:grid-cols-2">
                  <Field>
                    <FieldLabel for="ext-memory-mcp-recall-arg">Recall query argument</FieldLabel>
                    <Input id="ext-memory-mcp-recall-arg" v-model="mcpRecallQueryArg" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="query" @input="clearFeedback" />
                  </Field>
                  <Field v-if="mcpRetainTool !== '__none__'">
                    <FieldLabel for="ext-memory-mcp-retain-arg">Retain text argument</FieldLabel>
                    <Input id="ext-memory-mcp-retain-arg" v-model="mcpRetainTextArg" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="content" @input="clearFeedback" />
                  </Field>
                  <Field v-if="mcpForgetTool !== '__none__'">
                    <FieldLabel for="ext-memory-mcp-forget-arg">Forget ID argument</FieldLabel>
                    <Input id="ext-memory-mcp-forget-arg" v-model="mcpForgetIdArg" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="id" @input="clearFeedback" />
                  </Field>
                  <Field class="sm:col-span-2">
                    <FieldLabel for="ext-memory-mcp-scope-arg">Scope / bank argument (optional)</FieldLabel>
                    <Input id="ext-memory-mcp-scope-arg" v-model="mcpScopeArg" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="Leave blank if the MCP server handles scoping internally (e.g. bank_id, user_id)" @input="clearFeedback" />
                    <FieldDescription>When set, Meshstead passes the resolved per-person/room/agent bank key in this tool argument so private scopes stay isolated.</FieldDescription>
                  </Field>
                </div>

                <div class="grid gap-4 sm:grid-cols-2">
                  <Field>
                    <FieldLabel for="ext-memory-prefix">Bank prefix</FieldLabel>
                    <Input id="ext-memory-prefix" v-model="bankPrefix" type="text" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="Optional namespace prefix" @input="clearFeedback" />
                    <FieldDescription>Every bank key automatically includes the organization and scope so memories never mix across people.</FieldDescription>
                  </Field>
                  <Field>
                    <FieldLabel for="ext-memory-timeout">Timeout (seconds)</FieldLabel>
                    <Input id="ext-memory-timeout" v-model="timeoutSeconds" type="number" min="1" max="30" @input="clearFeedback" />
                  </Field>
                </div>

                <div class="rounded-lg border bg-card p-3.5">
                  <label class="flex cursor-pointer items-start gap-3">
                    <Checkbox id="ext-memory-isolate-agent" class="mt-0.5" :model-value="isolatePrivateByAgent" @update:model-value="(v) => { isolatePrivateByAgent = v === true; clearFeedback() }" />
                    <span class="space-y-1">
                      <span class="block text-sm font-medium leading-none">Separate private memory banks per agent</span>
                      <span class="block text-xs text-muted-foreground">Give each agent its own isolated private bank per person instead of sharing one private bank across all agents.</span>
                    </span>
                  </label>
                </div>

                <ExternalMemoryBankMappings
                  :mappings="bankMappings"
                  :computed-banks="computedBanks"
                  :banks-pending="banksPending"
                  :people="people"
                  :rooms="rooms"
                  :groups="groups"
                  :agents="agents"
                  :org-id="view?.orgId ?? undefined"
                  @add="addMapping"
                  @remove="removeMapping"
                  @change="clearFeedback"
                />
              </div>
            </details>
          </template>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="testResult" data-testid="ext-memory-test-result" class="flex items-center gap-2 text-sm">
            <Badge :variant="testResult.reachable ? 'default' : 'destructive'">{{ testResult.reachable ? 'Reachable' : 'Unreachable' }}</Badge>
            <span v-if="testResult.statusCode !== null" class="text-muted-foreground">HTTP {{ testResult.statusCode }}</span>
            <span class="text-muted-foreground">{{ testResult.latencyMs }} ms</span>
          </div>

          <div class="flex flex-wrap items-center gap-2 pt-1">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy">Save</Button>
            <Button v-if="providerKind !== 'None'" type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy || testing" @click="runTest">{{ testing ? 'Testing…' : 'Test connection' }}</Button>
            <Button v-if="isEnabled" type="button" variant="outline" class="pointer-coarse:min-h-11 text-destructive hover:bg-destructive/10" :disabled="busy" @click="confirmingRemove = true">Remove</Button>
            <Button type="button" variant="ghost" class="pointer-coarse:min-h-11" :disabled="busy" @click="cancelEdit">Cancel</Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>

    <ConfirmDialog
      v-model:open="confirmingRemove"
      title="Remove external memory provider?"
      description="Agents will fall back to Meshstead's built-in memory. Saved external memory credentials and custom bank mappings will be cleared."
      confirm-label="Remove provider"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-ext-memory"
      :busy="busy"
      @confirm="handleConfirmRemove"
    />
  </Card>
</template>
