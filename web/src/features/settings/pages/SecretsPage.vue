<script setup lang="ts">
import { Check, Copy, KeyRound, Pencil, Plus, Sparkles, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { refAutoReset, useClipboard } from '@vueuse/core'
import { computed, ref, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { deleteSecret, generateSshKeySecret, listSecrets, saveSecret, type SecretKind, type UserSecretView } from '../secretsApi'

const queryClient = useQueryClient()
const query = useQuery({ queryKey: keys.secrets.mine(), queryFn: listSecrets })
const idPrefix = useId()

const data = computed(() => query.data.value)
const secrets = computed(() => data.value?.secrets ?? [])
const keyConfigured = computed(() => data.value?.keyConfigured ?? true)

const showForm = shallowRef(false)
const editingName = ref<string | null>(null)
const name = ref('')
const kind = ref<SecretKind>('token')
const description = ref('')
const username = ref('')
const value = ref('')
const allowedHostsText = ref('')
const allowUrlSubstitution = ref(false)
const allowBodySubstitution = ref(false)
const generatedPublicKey = ref<{ name: string; publicKey: string } | null>(null)
const { copy } = useClipboard({ copiedDuring: 2000 })
const copiedKeyName = refAutoReset<string | null>(null, 2000)

const formVisible = computed(() =>
  editingName.value !== null || showForm.value || (!query.isPending.value && Boolean(data.value) && secrets.value.length === 0),
)

const previewEnvVars = computed(() => {
  const n = (editingName.value ?? name.value).trim().toUpperCase() || 'SECRET_NAME'
  if (kind.value === 'login') return [`${n}_USERNAME`, `${n}_PASSWORD`]
  if (kind.value === 'ssh_key') return username.value.trim() ? [`${n}_FILE`, `${n}_USERNAME`] : [`${n}_FILE`]
  return [n]
})

function resetForm() {
  editingName.value = null
  showForm.value = false
  name.value = ''
  kind.value = 'token'
  description.value = ''
  username.value = ''
  value.value = ''
  allowedHostsText.value = ''
  allowUrlSubstitution.value = false
  allowBodySubstitution.value = false
}

function startEdit(s: UserSecretView) {
  editingName.value = s.name
  showForm.value = true
  name.value = s.name
  kind.value = s.kind
  description.value = s.description
  username.value = s.username ?? ''
  value.value = ''
  allowedHostsText.value = (s.allowedHosts ?? []).join('\n')
  allowUrlSubstitution.value = Boolean(s.allowedHosts?.length && s.allowUrlSubstitution)
  allowBodySubstitution.value = Boolean(s.allowedHosts?.length && s.allowBodySubstitution)
  generatedPublicKey.value = null
}

const parseAllowedHosts = () =>
  allowedHostsText.value
    .split(/[\s,]+/)
    .map((h) => h.trim())
    .filter(Boolean)

const hasAllowedHosts = computed(() => kind.value !== 'ssh_key' && parseAllowedHosts().length > 0)

watch(hasAllowedHosts, (pinned) => {
  if (!pinned) {
    allowUrlSubstitution.value = false
    allowBodySubstitution.value = false
  }
})

const save = useMutation({
  mutationFn: () => {
    const parsedHosts = parseAllowedHosts()
    const pinned = kind.value !== 'ssh_key' && parsedHosts.length > 0
    return saveSecret({
      name: (editingName.value ?? name.value).trim().toUpperCase(),
      kind: kind.value,
      description: description.value.trim(),
      username: kind.value === 'token' ? undefined : username.value.trim(),
      value: value.value || undefined,
      allowedHosts: kind.value === 'ssh_key'
        ? undefined
        : (editingName.value !== null || parsedHosts.length > 0 ? parsedHosts : undefined),
      allowUrlSubstitution: pinned ? allowUrlSubstitution.value : undefined,
      allowBodySubstitution: pinned ? allowBodySubstitution.value : undefined,
    })
  },
  onSuccess: (saved) => {
    toast.success(editingName.value ? `Updated ${saved.name}.` : `Saved ${saved.name}.`)
    resetForm()
    return queryClient.invalidateQueries({ queryKey: keys.secrets.root() })
  },
})

const generateKey = useMutation({
  mutationFn: () =>
    generateSshKeySecret({
      name: (editingName.value ?? name.value).trim().toUpperCase(),
      description: description.value.trim(),
      username: username.value.trim(),
    }),
  onSuccess: (saved) => {
    toast.success(`Generated SSH key ${saved.name}.`)
    generatedPublicKey.value = saved.publicKey ? { name: saved.name, publicKey: saved.publicKey } : null
    resetForm()
    return queryClient.invalidateQueries({ queryKey: keys.secrets.root() })
  },
})

async function copyPublicKey(secretName: string, pubKey: string) {
  try {
    await copy(pubKey)
    copiedKeyName.value = secretName
    toast.success(`Copied ${secretName} public key.`)
  } catch {
    toast.error('Could not copy to clipboard.')
  }
}

const deleting = ref<UserSecretView | null>(null)
const deleteDialogOpen = computed({
  get: () => deleting.value !== null,
  set: (open: boolean) => { if (!open) deleting.value = null },
})
const remove = useMutation({
  mutationFn: (secretName: string) => deleteSecret(secretName),
  onSuccess: (_res, secretName) => {
    toast.success(`Removed ${secretName}.`)
    deleting.value = null
    if (editingName.value === secretName) resetForm()
    if (generatedPublicKey.value?.name === secretName) generatedPublicKey.value = null
    return queryClient.invalidateQueries({ queryKey: keys.secrets.root() })
  },
})

const pending = computed(() => save.isPending.value || generateKey.isPending.value || remove.isPending.value)
const hasName = computed(() => Boolean((editingName.value ?? name.value).trim()))
const canSave = computed(() => !pending.value && keyConfigured.value && hasName.value && (editingName.value !== null || value.value.trim().length > 0))
const canGenerateKey = computed(() => !pending.value && keyConfigured.value && hasName.value)

const formError = computed(() => {
  const e = save.error.value ?? generateKey.error.value ?? remove.error.value
  return e ? (e instanceof ApiError ? e.message : 'Could not save secret.') : null
})
const loadError = computed(() => {
  const e = query.error.value
  return e ? (e instanceof ApiError ? e.message : 'Your secrets could not be loaded.') : null
})

const kindLabel = (k: SecretKind) => (k === 'login' ? 'Login' : k === 'ssh_key' ? 'SSH key' : 'Token')
const substitutionScopeLabel = (s: UserSecretView) => {
  if (s.allowUrlSubstitution && s.allowBodySubstitution) return 'Headers + URL + Body'
  if (s.allowBodySubstitution) return 'Headers + Body'
  if (s.allowUrlSubstitution) return 'Headers + URL'
  return 'Headers only'
}
</script>

<template>
  <AdminPage
    title="Secrets"
    description="Saved API tokens, username/password logins, and SSH keys injected per command in your private chats and scheduled jobs. Values are sealed on this server and never shown again."
  >
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <p v-if="data && !keyConfigured" data-key-missing role="status" class="rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm text-notice-foreground">
      Saving secrets is disabled until a secrets key is configured on this server.
    </p>

    <Card v-if="generatedPublicKey" data-generated-public-key class="border-primary/40 bg-primary/5">
      <CardHeader class="pb-2">
        <CardTitle class="text-base">Add {{ generatedPublicKey.name }} public key to your hosts</CardTitle>
        <CardDescription>Copy this line into <code class="font-mono text-xs">~/.ssh/authorized_keys</code> on the target machines.</CardDescription>
      </CardHeader>
      <CardContent class="flex flex-col gap-2">
        <pre class="overflow-x-auto rounded-lg border bg-card p-2.5 font-mono text-xs">{{ generatedPublicKey.publicKey }}</pre>
        <div class="flex gap-2">
          <Button type="button" size="sm" variant="outline" data-copy-generated-public-key class="pointer-coarse:min-h-11" @click="copyPublicKey(generatedPublicKey.name, generatedPublicKey.publicKey)">
            <Check v-if="copiedKeyName === generatedPublicKey.name" class="size-3.5" />
            <Copy v-else class="size-3.5" />
            <span>{{ copiedKeyName === generatedPublicKey.name ? 'Copied' : 'Copy public key' }}</span>
          </Button>
          <Button type="button" size="sm" variant="ghost" class="pointer-coarse:min-h-11" @click="generatedPublicKey = null">Dismiss</Button>
        </div>
      </CardContent>
    </Card>

    <div v-if="query.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your secrets">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <template v-else-if="secrets.length">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <h2 class="font-serif text-base font-semibold text-foreground">Saved secrets</h2>
        <Button
          type="button"
          variant="outline"
          size="sm"
          data-toggle-secret-form
          class="pointer-coarse:min-h-11"
          :disabled="!keyConfigured && !formVisible"
          @click="formVisible ? resetForm() : (showForm = true)"
        >
          <Plus v-if="!formVisible" data-icon="inline-start" />
          {{ formVisible ? 'Hide form' : 'New secret' }}
        </Button>
      </div>

      <ul data-secrets-list class="flex flex-col gap-3">
        <li v-for="s in secrets" :key="s.name" :data-secret-row="s.name" class="flex flex-wrap items-start justify-between gap-3 rounded-2xl border bg-card p-4 shadow-soft">
          <div class="flex min-w-0 flex-1 flex-col gap-1.5">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-mono text-sm font-semibold text-card-foreground">{{ s.name }}</span>
              <Badge variant="outline">{{ kindLabel(s.kind) }}</Badge>
              <Badge v-if="s.allowedHosts?.length" :data-secret-host-bound="s.name" variant="outline" class="border-primary/40 text-primary">Host-bound</Badge>
              <Badge v-if="s.allowedHosts?.length" :data-secret-scope="s.name" variant="outline" class="text-xs text-muted-foreground">{{ substitutionScopeLabel(s) }}</Badge>
              <Badge v-for="env in s.envVars" :key="env" variant="secondary" class="font-mono text-xs">{{ env }}</Badge>
            </div>
            <p v-if="s.username" data-secret-row-username class="text-xs text-muted-foreground">Username: {{ s.username }}</p>
            <p v-if="s.allowedHosts?.length" :data-secret-row-hosts="s.name" class="text-xs text-muted-foreground">
              Pinned hosts: <code class="font-mono">{{ s.allowedHosts.join(', ') }}</code>
            </p>
            <p v-if="s.description" class="text-sm text-muted-foreground">{{ s.description }}</p>
          </div>
          <div class="flex shrink-0 flex-wrap gap-2">
            <Button v-if="s.publicKey" type="button" variant="outline" size="sm" :data-secret-copy-public-key="s.name" class="pointer-coarse:min-h-11" :disabled="pending" @click="copyPublicKey(s.name, s.publicKey!)">
              <Check v-if="copiedKeyName === s.name" class="size-3.5" />
              <Copy v-else class="size-3.5" />
              <span>{{ copiedKeyName === s.name ? 'Copied' : 'Copy public key' }}</span>
            </Button>
            <Button type="button" variant="outline" size="sm" :data-secret-edit="s.name" class="pointer-coarse:min-h-11" :disabled="pending" @click="startEdit(s)">
              <Pencil class="size-3.5" />
              <span>Edit</span>
            </Button>
            <Button type="button" variant="outline" size="sm" :data-secret-delete="s.name" class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11" :disabled="pending" @click="deleting = s">
              <Trash2 class="size-3.5" />
              <span>Delete</span>
            </Button>
          </div>
        </li>
      </ul>
    </template>

    <Empty v-else-if="data && !secrets.length" data-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><KeyRound class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No saved secrets yet</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Add an API token, login, or SSH key below for agents and scheduled jobs to use without exposing raw keys.</EmptyDescription>
      </EmptyHeader>
    </Empty>

    <Card v-if="formVisible" data-secret-form-card>
      <CardHeader>
        <CardTitle class="text-base">{{ editingName ? `Edit ${editingName}` : 'Add a secret' }}</CardTitle>
        <CardDescription>
          Available in private threads and scheduled jobs only (never shared rooms). Commands receive them only when approved or granted on the job.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-3" @submit.prevent="save.mutate()">
          <p v-if="formError" data-secret-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">{{ formError }}</p>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-name`">Name</Label>
              <Input
                :id="`${idPrefix}-name`"
                v-model="name"
                data-secret-name
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                :placeholder="kind === 'ssh_key' ? 'HOMELAB_SSH' : 'PAPERLESS_TOKEN'"
                :disabled="pending || editingName !== null || !keyConfigured"
                class="font-mono uppercase"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label>Type</Label>
              <div class="flex flex-wrap gap-2">
                <Button type="button" data-secret-kind-token class="pointer-coarse:min-h-11" :variant="kind === 'token' ? 'default' : 'outline'" size="sm" :disabled="pending || editingName !== null || !keyConfigured" @click="kind = 'token'">API key / token</Button>
                <Button type="button" data-secret-kind-login class="pointer-coarse:min-h-11" :variant="kind === 'login' ? 'default' : 'outline'" size="sm" :disabled="pending || editingName !== null || !keyConfigured" @click="kind = 'login'">Username &amp; password</Button>
                <Button type="button" data-secret-kind-ssh-key class="pointer-coarse:min-h-11" :variant="kind === 'ssh_key' ? 'default' : 'outline'" size="sm" :disabled="pending || editingName !== null || !keyConfigured" @click="kind = 'ssh_key'">SSH key</Button>
              </div>
            </div>
          </div>

          <div v-if="kind === 'login'" class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-username`">Username</Label>
              <Input :id="`${idPrefix}-username`" v-model="username" data-secret-username autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="api-user" :disabled="pending || !keyConfigured" />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-value`">{{ editingName ? 'New password (optional)' : 'Password' }}</Label>
              <SecretInput :id="`${idPrefix}-value`" v-model="value" data-secret-value autocomplete="new-password" :placeholder="editingName ? 'Leave blank to keep existing password' : '••••••••'" :disabled="pending || !keyConfigured" />
            </div>
          </div>

          <div v-else-if="kind === 'ssh_key'" class="flex flex-col gap-3">
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-ssh-username`">Default SSH username (optional)</Label>
              <Input :id="`${idPrefix}-ssh-username`" v-model="username" data-secret-username autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="patchbot" :disabled="pending || !keyConfigured" />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label :for="`${idPrefix}-ssh-value`">{{ editingName ? 'Replace private key (optional)' : 'Private key (paste PEM/OpenSSH, or click Generate SSH key below)' }}</Label>
              <Textarea :id="`${idPrefix}-ssh-value`" v-model="value" data-secret-ssh-key-value rows="4" autocorrect="off" autocapitalize="none" spellcheck="false" class="font-mono text-xs" :placeholder="editingName ? 'Leave blank to keep existing key' : '-----BEGIN OPENSSH PRIVATE KEY-----'" :disabled="pending || !keyConfigured" />
            </div>
          </div>

          <div v-else class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-value`">{{ editingName ? 'New secret value (optional)' : 'Secret value' }}</Label>
            <SecretInput :id="`${idPrefix}-value`" v-model="value" data-secret-value autocomplete="new-password" :placeholder="editingName ? 'Leave blank to keep existing value' : '••••••••'" :disabled="pending || !keyConfigured" />
          </div>

          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-description`">Description (shown to agents)</Label>
            <Input :id="`${idPrefix}-description`" v-model="description" data-secret-description :placeholder="kind === 'ssh_key' ? 'Daily security updates on homelab Linux hosts' : 'Paperless-ngx API token for receipt sweeps'" :disabled="pending || !keyConfigured" />
          </div>

          <div v-if="kind !== 'ssh_key'" class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-allowed-hosts`">Allowed hosts (optional)</Label>
            <Textarea
              :id="`${idPrefix}-allowed-hosts`"
              v-model="allowedHostsText"
              data-secret-allowed-hosts
              rows="2"
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              class="font-mono text-xs"
              placeholder="api.example.com&#10;*.internal.example"
              :disabled="pending || !keyConfigured"
            />
            <p class="text-xs text-muted-foreground">
              When pinned, commands receive an opaque placeholder instead of the real secret; core injects the real credential only on outbound HTTPS requests matching these host(s).
            </p>
            <div v-if="hasAllowedHosts" data-secret-substitution-options class="mt-1 flex flex-col gap-2 rounded-xl border border-border bg-muted/25 p-3">
              <label :for="`${idPrefix}-allow-body`" class="flex cursor-pointer items-start gap-2.5 text-sm">
                <Checkbox :id="`${idPrefix}-allow-body`" data-secret-allow-body class="mt-0.5" :model-value="allowBodySubstitution" :disabled="pending || !keyConfigured" @update:model-value="(v) => { allowBodySubstitution = v === true }" />
                <span class="min-w-0">
                  <span class="block font-medium text-foreground">Allow substitution in request bodies</span>
                  <span class="block text-xs text-muted-foreground">Enable for APIs that require credentials in JSON or form bodies.</span>
                </span>
              </label>
              <label :for="`${idPrefix}-allow-url`" class="flex cursor-pointer items-start gap-2.5 text-sm">
                <Checkbox :id="`${idPrefix}-allow-url`" data-secret-allow-url class="mt-0.5" :model-value="allowUrlSubstitution" :disabled="pending || !keyConfigured" @update:model-value="(v) => { allowUrlSubstitution = v === true }" />
                <span class="min-w-0">
                  <span class="block font-medium text-foreground">Allow substitution in URL paths and query strings</span>
                  <span class="block text-xs text-muted-foreground">Less secure because URLs commonly appear in logs and proxies.</span>
                </span>
              </label>
            </div>
          </div>

          <p class="text-xs text-muted-foreground">
            <template v-if="kind === 'ssh_key'">
              Sealed on the server and brokered per command over <code class="font-mono text-[0.75rem]">SSH_AUTH_SOCK</code> so the private key never enters the workspace (Ed25519 generated by default; auto-used by <code class="font-mono text-[0.75rem]">ssh</code>/<code class="font-mono text-[0.75rem]">scp</code>/<code class="font-mono text-[0.75rem]">sftp</code>/<code class="font-mono text-[0.75rem]">rsync</code>/<code class="font-mono text-[0.75rem]">git</code>/<code class="font-mono text-[0.75rem]">ansible</code>):
            </template>
            <template v-else>
              Injects environment variable{{ previewEnvVars.length > 1 ? 's' : '' }}:
            </template>
            <code v-for="(env, idx) in previewEnvVars" :key="env" class="rounded bg-muted px-1 py-0.5 font-mono text-[0.75rem]">{{ idx > 0 ? `, ${env}` : env }}</code>
          </p>

          <div class="flex flex-wrap gap-2">
            <Button type="submit" data-secret-save class="pointer-coarse:min-h-11" :disabled="!canSave">
              {{ editingName ? 'Save changes' : 'Save secret' }}
            </Button>
            <Button v-if="kind === 'ssh_key'" type="button" variant="outline" data-secret-generate-ssh-key class="pointer-coarse:min-h-11" :disabled="!canGenerateKey" @click="generateKey.mutate()">
              <Sparkles class="size-3.5" />
              <span>{{ editingName ? 'Rotate & generate SSH key' : 'Generate SSH key' }}</span>
            </Button>
            <Button v-if="editingName || secrets.length > 0" type="button" data-secret-cancel variant="outline" class="pointer-coarse:min-h-11" :disabled="pending" @click="resetForm">Cancel</Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <ConfirmDialog
      v-model:open="deleteDialogOpen"
      :title="`Delete '${deleting?.name ?? ''}'?`"
      description="Commands and jobs referencing this secret will no longer have its value injected."
      confirm-label="Delete secret"
      confirming-label="Deleting…"
      confirm-test-id="secret-confirm-delete"
      variant="destructive"
      :busy="remove.isPending.value"
      @confirm="deleting && remove.mutate(deleting.name)"
    />
  </AdminPage>
</template>
