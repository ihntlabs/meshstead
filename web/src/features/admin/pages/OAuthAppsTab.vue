<script setup lang="ts">
import { Check, Copy, KeyRound, Pencil, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, reactive, ref, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import {
  deleteAdminOAuthClient,
  getAdminOAuthClients,
  type OAuthClientAdminView,
  putAdminOAuthClient,
} from '@/features/settings/oauthApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { RouterLink } from 'vue-router'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'

const idPrefix = useId()
const queryClient = useQueryClient()
const query = useQuery({ queryKey: keys.oauthClients.admin(), queryFn: getAdminOAuthClients })

const form = reactive<Record<string, { enabled: boolean; clientId: string; clientSecret: string }>>({})
const editingProviders = shallowRef<Set<string>>(new Set())
const removing = ref<OAuthClientAdminView | null>(null)
const copiedProvider = ref<string | null>(null)
const { copy } = useClipboard()

const removeDialogOpen = computed({
  get: () => removing.value !== null,
  set: (value: boolean) => {
    if (!value && !removeMutation.isPending.value) removing.value = null
  },
})

watch(
  () => query.data.value,
  (apps) => {
    if (!apps) return
    for (const entry of apps) {
      form[entry.provider] = {
        enabled: entry.enabled,
        clientId: entry.clientId,
        clientSecret: '',
      }
    }
  },
  { immediate: true },
)

const apps = computed(() => query.data.value ?? [])

function ensureForm(provider: string) {
  if (!form[provider])
    form[provider] = { enabled: false, clientId: '', clientSecret: '' }
  return form[provider]
}

function isFormOpen(app: OAuthClientAdminView) {
  return !app.configured || editingProviders.value.has(app.provider)
}

function startEdit(app: OAuthClientAdminView) {
  form[app.provider] = {
    enabled: app.enabled,
    clientId: app.clientId,
    clientSecret: '',
  }
  const next = new Set(editingProviders.value)
  next.add(app.provider)
  editingProviders.value = next
}

function stopEdit(app: OAuthClientAdminView) {
  form[app.provider] = {
    enabled: app.enabled,
    clientId: app.clientId,
    clientSecret: '',
  }
  const next = new Set(editingProviders.value)
  next.delete(app.provider)
  editingProviders.value = next
}

const saveMutation = useMutation({
  mutationFn: ({ provider }: { provider: string }) => {
    const state = ensureForm(provider)
    return putAdminOAuthClient(provider, {
      enabled: state.enabled,
      clientId: state.clientId.trim(),
      clientSecret: state.clientSecret.trim() || null,
    })
  },
  onSuccess: async (saved) => {
    ensureForm(saved.provider).clientSecret = ''
    const next = new Set(editingProviders.value)
    next.delete(saved.provider)
    editingProviders.value = next
    toast.success(`Saved ${saved.displayName} settings.`)
    await queryClient.invalidateQueries({ queryKey: keys.oauthClients.root() })
  },
})

const removeMutation = useMutation({
  mutationFn: (provider: string) => deleteAdminOAuthClient(provider),
  onSuccess: async (cleared) => {
    removing.value = null
    ensureForm(cleared.provider).clientSecret = ''
    const next = new Set(editingProviders.value)
    next.delete(cleared.provider)
    editingProviders.value = next
    toast.success(`Removed ${cleared.displayName} configuration.`)
    await queryClient.invalidateQueries({ queryKey: keys.oauthClients.root() })
  },
})

async function copyCallback(provider: string, url: string) {
  await copy(url)
  copiedProvider.value = provider
  setTimeout(() => {
    if (copiedProvider.value === provider) copiedProvider.value = null
  }, 1800)
}

function errorFor(provider: string): string | null {
  if (saveMutation.error.value && saveMutation.variables.value?.provider === provider)
    return saveMutation.error.value instanceof ApiError ? saveMutation.error.value.message : 'Could not save OAuth client.'
  return null
}

const loadError = computed(() =>
  query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : 'Could not load OAuth apps.') : null,
)
</script>

<template>
  <div class="flex flex-col gap-4">
    <p class="text-sm text-muted-foreground">
      Configure organization-wide OAuth apps so members can connect supported integrations with one click.
      Manual credentials and Personal Access Tokens continue to work even when OAuth is off.
    </p>

    <div
      v-if="loadError"
      data-oauth-error
      role="alert"
      class="flex items-center justify-between gap-3 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm text-destructive"
    >
      <span class="font-semibold">{{ loadError }}</span>
      <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" @click="query.refetch()">Retry</Button>
    </div>

    <Skeleton v-else-if="query.isPending.value" class="h-64 rounded-2xl" />

    <Empty v-else-if="apps.length === 0" data-oauth-empty class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><KeyRound class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No OAuth apps available</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Enable an integration module such as GitHub or Mail &amp; Calendar under
          <RouterLink to="/admin/integrations?tab=plugins" class="font-medium text-foreground underline underline-offset-2">Plugins &amp; MCP</RouterLink>
          to configure its OAuth app here.
        </EmptyDescription>
      </EmptyHeader>
    </Empty>

    <div v-else class="grid gap-4 lg:grid-cols-2">
      <Card v-for="app in apps" :key="app.provider" :data-oauth-admin-card="app.provider">
        <CardHeader>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <CardTitle class="flex items-center gap-2 text-base">
              <KeyRound class="size-4 text-muted-foreground" />
              <span>{{ app.displayName }}</span>
            </CardTitle>
            <div class="flex flex-wrap items-center gap-1.5">
              <Badge v-if="app.configured" variant="default">
                {{ app.source === 'env' ? 'Env fallback active' : 'Configured' }}
              </Badge>
              <Badge v-else variant="outline">Not configured</Badge>
              <Badge v-if="app.configured && !app.enabled" variant="secondary">Disabled</Badge>
            </div>
          </div>
          <CardDescription>{{ app.setupHelp }}</CardDescription>
        </CardHeader>

        <CardContent class="flex flex-col gap-4">
          <!-- Calm summary card when already configured and not editing -->
          <div v-if="!isFormOpen(app)" :data-oauth-summary="app.provider" class="flex flex-col gap-3">
            <div class="flex flex-col gap-1.5 rounded-xl border bg-muted/25 px-3.5 py-3 text-xs">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <span class="text-muted-foreground">Client ID</span>
                <code class="truncate font-mono font-medium text-foreground">
                  {{ app.clientId || 'Configured via environment' }}
                </code>
              </div>
              <div class="flex flex-wrap items-center justify-between gap-2">
                <span class="text-muted-foreground">Client Secret</span>
                <span class="font-mono text-foreground">
                  {{ app.clientSecretSet ? (app.clientSecretLast4 ? `••••${app.clientSecretLast4}` : 'Via environment') : 'Not set' }}
                </span>
              </div>
              <div class="flex flex-wrap items-center justify-between gap-2">
                <span class="text-muted-foreground">Member access</span>
                <span class="font-medium text-foreground">{{ app.enabled ? 'Enabled' : 'Disabled' }}</span>
              </div>
            </div>

            <div class="flex flex-wrap items-center justify-between gap-2">
              <Button
                type="button"
                variant="outline"
                size="sm"
                class="pointer-coarse:min-h-11"
                :data-oauth-edit="app.provider"
                :disabled="saveMutation.isPending.value || removeMutation.isPending.value"
                @click="startEdit(app)"
              >
                <Pencil class="size-3.5" />
                Edit
              </Button>
              <Button
                v-if="app.source === 'org'"
                type="button"
                variant="outline"
                size="sm"
                class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
                :data-oauth-remove="app.provider"
                :disabled="saveMutation.isPending.value || removeMutation.isPending.value"
                @click="removing = app"
              >
                <Trash2 class="size-3.5" />
                Remove
              </Button>
            </div>
          </div>

          <!-- Setup / edit form -->
          <template v-else>
            <div class="flex flex-col gap-1">
              <Label class="text-xs text-muted-foreground">Authorized redirect / callback URL</Label>
              <div class="flex items-center gap-2">
                <Input :model-value="app.callbackUrl" readonly class="font-mono text-xs" />
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  class="shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
                  :aria-label="`Copy ${app.provider} callback URL`"
                  @click="copyCallback(app.provider, app.callbackUrl)"
                >
                  <Check v-if="copiedProvider === app.provider" class="size-4" />
                  <Copy v-else class="size-4" />
                </Button>
              </div>
            </div>

            <form class="flex flex-col gap-3" @submit.prevent="saveMutation.mutate({ provider: app.provider })">
              <label class="flex cursor-pointer items-center gap-2 text-sm">
                <Checkbox
                  :model-value="ensureForm(app.provider).enabled"
                  @update:model-value="(v) => { ensureForm(app.provider).enabled = v === true }"
                />
                <span>Enable {{ app.displayName }} for members</span>
              </label>

              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-client-id-${app.provider}`">Client ID</Label>
                <Input
                  :id="`${idPrefix}-client-id-${app.provider}`"
                  v-model="ensureForm(app.provider).clientId"
                  :data-oauth-client-id="app.provider"
                  autocomplete="off"
                  autocorrect="off"
                  autocapitalize="off"
                  spellcheck="false"
                />
              </div>

              <div class="flex flex-col gap-1.5">
                <Label :for="`${idPrefix}-client-secret-${app.provider}`">Client Secret</Label>
                <SecretInput
                  :id="`${idPrefix}-client-secret-${app.provider}`"
                  v-model="ensureForm(app.provider).clientSecret"
                  :data-oauth-client-secret="app.provider"
                  autocomplete="off"
                  :placeholder="
                    app.clientSecretSet
                      ? app.clientSecretLast4
                        ? `Saved (••••${app.clientSecretLast4}) — leave blank to keep`
                        : 'Saved via environment — enter to override'
                      : 'Enter client secret'
                  "
                />
              </div>

              <p v-if="errorFor(app.provider)" class="text-sm text-destructive" role="alert">{{ errorFor(app.provider) }}</p>

              <div class="flex flex-wrap items-center justify-between gap-2 pt-1">
                <div class="flex flex-wrap items-center gap-2">
                  <Button type="submit" class="pointer-coarse:min-h-11" :disabled="saveMutation.isPending.value || removeMutation.isPending.value">
                    {{ saveMutation.isPending.value && saveMutation.variables.value?.provider === app.provider ? 'Saving…' : 'Save' }}
                  </Button>
                  <Button
                    v-if="app.configured"
                    type="button"
                    variant="outline"
                    class="pointer-coarse:min-h-11"
                    :data-oauth-cancel="app.provider"
                    :disabled="saveMutation.isPending.value || removeMutation.isPending.value"
                    @click="stopEdit(app)"
                  >
                    Cancel
                  </Button>
                </div>
                <Button
                  v-if="app.source === 'org'"
                  type="button"
                  variant="outline"
                  size="sm"
                  class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
                  :disabled="saveMutation.isPending.value || removeMutation.isPending.value"
                  @click="removing = app"
                >
                  <Trash2 class="size-3.5" />
                  Remove
                </Button>
              </div>
            </form>
          </template>
        </CardContent>
      </Card>
    </div>

    <ConfirmDialog
      v-model:open="removeDialogOpen"
      :title="`Remove ${removing?.displayName ?? 'OAuth'} config?`"
      description="Members will no longer see the one-click OAuth connect button unless environment fallback variables are configured. Existing connected accounts stay active."
      confirm-label="Remove"
      confirming-label="Removing…"
      variant="destructive"
      :busy="removeMutation.isPending.value"
      @confirm="removing && removeMutation.mutate(removing.provider)"
    />
  </div>
</template>
