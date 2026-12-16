<script setup lang="ts">
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { useExternalMemory } from '../composables/useExternalMemory'
import ExternalMemoryBankMappings from './ExternalMemoryBankMappings.vue'
import HindsightConfigForm from './HindsightConfigForm.vue'

const {
  setting,
  view,
  providerKind,
  baseUrl,
  bankPrefix,
  apiKey,
  mode,
  timeoutSeconds,
  isolatePrivateByAgent,
  bankMappings,
  mcpServerSlug,
  mcpRecallTool,
  mcpRecallQueryArg,
  mcpRetainTool,
  mcpRetainTextArg,
  mcpScopeArg,
  mcpServers,
  selectedMcpServer,
  mcpTools,
  people,
  rooms,
  groups,
  agents,
  computedBanks,
  banksPending,
  keyPlaceholder,
  refusal,
  testResult,
  busy,
  testing,
  loadError,
  clearFeedback,
  onSelectMcpServer,
  onSelectRecallTool,
  onSelectRetainTool,
  addMapping,
  removeMapping,
  submit,
  runTest,
  runRemove,
} = useExternalMemory()
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>External memory provider</CardTitle>
      <CardDescription>
        Meshstead includes built-in Postgres/pgvector memory by default. Optionally connect Hindsight natively or bind any MCP memory plugin (Mem0, Zep, Qdrant, Supermemory, etc.) for automatic per-turn recall and retain.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <p
        v-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ loadError }}
      </p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-4" aria-busy="true">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel for="ext-memory-provider">Provider</FieldLabel>
            <Select v-model="providerKind" @update:model-value="clearFeedback">
              <SelectTrigger id="ext-memory-provider" class="w-full">
                <SelectValue />
              </SelectTrigger>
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
              <router-link to="/settings/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Credentials → Plugins &amp; MCP</router-link>.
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
                  <router-link to="/settings/integrations?tab=plugins" class="underline hover:text-foreground">Integrations &amp; Credentials → Plugins &amp; MCP</router-link>
                  first.
                </p>
                <Select v-else :model-value="mcpServerSlug" @update:model-value="(v) => onSelectMcpServer(String(v))">
                  <SelectTrigger id="ext-memory-mcp-server" class="w-full">
                    <SelectValue placeholder="Choose an MCP server" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem v-for="s in mcpServers" :key="s.slug" :value="s.slug">
                        {{ s.name }} ({{ s.slug }})
                      </SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <div v-if="selectedMcpServer" class="grid gap-4 sm:grid-cols-2">
                <Field>
                  <FieldLabel for="ext-memory-mcp-recall-tool">Recall tool</FieldLabel>
                  <Select :model-value="mcpRecallTool" @update:model-value="(v) => onSelectRecallTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-recall-tool" class="w-full">
                      <SelectValue placeholder="Choose recall tool" />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">
                          {{ t.remoteName }}
                        </SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>

                <Field>
                  <FieldLabel for="ext-memory-mcp-recall-arg">Recall query argument</FieldLabel>
                  <Input
                    id="ext-memory-mcp-recall-arg"
                    v-model="mcpRecallQueryArg"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    placeholder="query"
                    @input="clearFeedback"
                  />
                </Field>

                <Field>
                  <FieldLabel for="ext-memory-mcp-retain-tool">Retain tool (optional)</FieldLabel>
                  <Select :model-value="mcpRetainTool" @update:model-value="(v) => onSelectRetainTool(String(v))">
                    <SelectTrigger id="ext-memory-mcp-retain-tool" class="w-full">
                      <SelectValue placeholder="None (read-only)" />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectGroup>
                        <SelectItem value="__none__">None (read-only recall)</SelectItem>
                        <SelectItem v-for="t in mcpTools" :key="t.remoteName" :value="t.remoteName">
                          {{ t.remoteName }}
                        </SelectItem>
                      </SelectGroup>
                    </SelectContent>
                  </Select>
                </Field>

                <Field v-if="mcpRetainTool !== '__none__'">
                  <FieldLabel for="ext-memory-mcp-retain-arg">Retain text argument</FieldLabel>
                  <Input
                    id="ext-memory-mcp-retain-arg"
                    v-model="mcpRetainTextArg"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    placeholder="content"
                    @input="clearFeedback"
                  />
                </Field>

                <Field class="sm:col-span-2">
                  <FieldLabel for="ext-memory-mcp-scope-arg">Scope / bank argument (optional)</FieldLabel>
                  <Input
                    id="ext-memory-mcp-scope-arg"
                    v-model="mcpScopeArg"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    placeholder="Leave blank if the MCP server handles scoping internally (e.g. bank_id, user_id)"
                    @input="clearFeedback"
                  />
                  <FieldDescription>
                    When set, Meshstead passes the resolved per-person/room/agent bank key in this tool argument so private scopes stay isolated.
                  </FieldDescription>
                </Field>
              </div>
            </template>

            <Field>
              <FieldLabel for="ext-memory-prefix">Bank prefix</FieldLabel>
              <Input
                id="ext-memory-prefix"
                v-model="bankPrefix"
                type="text"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="Optional namespace prefix"
                @input="clearFeedback"
              />
              <FieldDescription>
                Every bank key automatically includes the organization and scope (private person or room) so memories never mix across people.
              </FieldDescription>
            </Field>

            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="ext-memory-mode">Recall mode</FieldLabel>
                <Select v-model="mode" @update:model-value="clearFeedback">
                  <SelectTrigger id="ext-memory-mode" class="w-full">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem value="Augment">Augment (combine with built-in)</SelectItem>
                      <SelectItem value="ReplaceRecall">Replace recall (fallback on error)</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>

              <Field>
                <FieldLabel for="ext-memory-timeout">Timeout (seconds)</FieldLabel>
                <Input
                  id="ext-memory-timeout"
                  v-model="timeoutSeconds"
                  type="number"
                  min="1"
                  max="30"
                  @input="clearFeedback"
                />
              </Field>
            </div>

            <div class="rounded-lg border p-4 space-y-2">
              <label class="flex items-start gap-3 cursor-pointer">
                <Checkbox
                  id="ext-memory-isolate-agent"
                  class="mt-0.5"
                  :model-value="isolatePrivateByAgent"
                  @update:model-value="(v) => { isolatePrivateByAgent = v === true; clearFeedback() }"
                />
                <span class="space-y-1">
                  <span class="block text-sm font-medium leading-none">Separate private memory banks per agent</span>
                  <span class="block text-xs text-muted-foreground">
                    Give each agent its own isolated private bank per person instead of sharing one private bank across all agents.
                  </span>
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
          </template>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="testResult" data-testid="ext-memory-test-result" class="flex items-center gap-2 text-sm">
            <Badge :variant="testResult.reachable ? 'default' : 'destructive'">
              {{ testResult.reachable ? 'Reachable' : 'Unreachable' }}
            </Badge>
            <span v-if="testResult.statusCode !== null" class="text-muted-foreground">
              HTTP {{ testResult.statusCode }}
            </span>
            <span class="text-muted-foreground">{{ testResult.latencyMs }} ms</span>
          </div>

          <div class="flex flex-wrap items-center gap-2 pt-2">
            <Button type="submit" :disabled="busy">Save</Button>
            <Button
              v-if="providerKind !== 'None'"
              type="button"
              variant="outline"
              :disabled="busy || testing"
              @click="runTest"
            >
              {{ testing ? 'Testing…' : 'Test connection' }}
            </Button>
            <Button
              v-if="view && view.providerKind !== 'None'"
              type="button"
              variant="ghost"
              :disabled="busy"
              @click="runRemove"
            >
              Remove
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
