<script setup lang="ts">
import { KeyRound, Pencil, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { deleteSecret, listSecrets, saveSecret, type SecretKind, type UserSecretView } from '../secretsApi'

const queryClient = useQueryClient()
const query = useQuery({ queryKey: keys.secrets.mine(), queryFn: listSecrets })

const data = computed(() => query.data.value)
const secrets = computed(() => data.value?.secrets ?? [])
const keyConfigured = computed(() => data.value?.keyConfigured ?? true)

const editingName = ref<string | null>(null)
const name = ref('')
const kind = ref<SecretKind>('token')
const description = ref('')
const username = ref('')
const value = ref('')

const previewEnvVars = computed(() => {
  const n = (editingName.value ?? name.value).trim().toUpperCase() || 'SECRET_NAME'
  return kind.value === 'login' ? [`${n}_USERNAME`, `${n}_PASSWORD`] : [n]
})

function resetForm() {
  editingName.value = null
  name.value = ''
  kind.value = 'token'
  description.value = ''
  username.value = ''
  value.value = ''
}

function startEdit(s: UserSecretView) {
  editingName.value = s.name
  name.value = s.name
  kind.value = s.kind
  description.value = s.description
  username.value = s.username ?? ''
  value.value = ''
}

const save = useMutation({
  mutationFn: () =>
    saveSecret({
      name: (editingName.value ?? name.value).trim().toUpperCase(),
      kind: kind.value,
      description: description.value.trim(),
      username: kind.value === 'login' ? username.value.trim() : undefined,
      value: value.value || undefined,
    }),
  onSuccess: (saved) => {
    toast.success(editingName.value ? `Updated ${saved.name}.` : `Saved ${saved.name}.`)
    resetForm()
    return queryClient.invalidateQueries({ queryKey: keys.secrets.root() })
  },
})

const deleting = ref<UserSecretView | null>(null)
const remove = useMutation({
  mutationFn: (secretName: string) => deleteSecret(secretName),
  onSuccess: (_res, secretName) => {
    toast.success(`Removed ${secretName}.`)
    deleting.value = null
    if (editingName.value === secretName) resetForm()
    return queryClient.invalidateQueries({ queryKey: keys.secrets.root() })
  },
})

const pending = computed(() => save.isPending.value || remove.isPending.value)

const formError = computed(() => {
  const e = save.error.value ?? remove.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'That could not be saved.'
})

const loadError = computed(() => {
  const e = query.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your secrets could not be loaded.'
})
</script>

<template>
  <AdminPage
    title="Secrets"
    description="Saved API tokens and username/password logins injected per command in your private chats and scheduled jobs. Values are sealed on this server and never shown again."
  >
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <p v-if="data && !keyConfigured" data-key-missing role="status" class="rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm text-notice-foreground">
      Saving secrets is disabled until a secrets key is configured on this server.
    </p>

    <Card data-secret-form-card>
      <CardHeader>
        <CardTitle class="text-base">{{ editingName ? `Edit ${editingName}` : 'Add a secret' }}</CardTitle>
        <CardDescription>
          Available inside private chats and scheduled jobs only — never shared rooms. Commands receive them only when approved or granted on the job.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <form class="flex flex-col gap-3" @submit.prevent="save.mutate()">
          <p v-if="formError" data-secret-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-semibold text-destructive">{{ formError }}</p>

          <div class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="secret-name">Name</Label>
              <Input
                id="secret-name"
                v-model="name"
                data-secret-name
                placeholder="PAPERLESS_TOKEN"
                :disabled="pending || editingName !== null || !keyConfigured"
                class="font-mono uppercase"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label>Type</Label>
              <div class="flex gap-2">
                <Button
                  type="button"
                  data-secret-kind-token
                  :variant="kind === 'token' ? 'default' : 'outline'"
                  size="sm"
                  :disabled="pending || !keyConfigured"
                  @click="kind = 'token'"
                >API key / token</Button>
                <Button
                  type="button"
                  data-secret-kind-login
                  :variant="kind === 'login' ? 'default' : 'outline'"
                  size="sm"
                  :disabled="pending || !keyConfigured"
                  @click="kind = 'login'"
                >Username & password</Button>
              </div>
            </div>
          </div>

          <div v-if="kind === 'login'" class="grid gap-3 sm:grid-cols-2">
            <div class="flex flex-col gap-1.5">
              <Label for="secret-username">Username</Label>
              <Input
                id="secret-username"
                v-model="username"
                data-secret-username
                placeholder="api-user"
                :disabled="pending || !keyConfigured"
              />
            </div>
            <div class="flex flex-col gap-1.5">
              <Label for="secret-value">{{ editingName ? 'New password (optional)' : 'Password' }}</Label>
              <Input
                id="secret-value"
                v-model="value"
                data-secret-value
                type="password"
                autocomplete="new-password"
                :placeholder="editingName ? 'Leave blank to keep existing password' : '••••••••'"
                :disabled="pending || !keyConfigured"
              />
            </div>
          </div>

          <div v-else class="flex flex-col gap-1.5">
            <Label for="secret-value">{{ editingName ? 'New secret value (optional)' : 'Secret value' }}</Label>
            <Input
              id="secret-value"
              v-model="value"
              data-secret-value
              type="password"
              autocomplete="new-password"
              :placeholder="editingName ? 'Leave blank to keep existing value' : '••••••••'"
              :disabled="pending || !keyConfigured"
            />
          </div>

          <div class="flex flex-col gap-1.5">
            <Label for="secret-description">What it's for (shown to agents)</Label>
            <Input
              id="secret-description"
              v-model="description"
              data-secret-description
              placeholder="Paperless-ngx API token for receipt sweeps"
              :disabled="pending || !keyConfigured"
            />
          </div>

          <p class="text-xs text-muted-foreground">
            Injects environment variable{{ previewEnvVars.length > 1 ? 's' : '' }}:
            <code v-for="(env, idx) in previewEnvVars" :key="env" class="rounded bg-muted px-1 py-0.5 font-mono text-[0.75rem]">{{ idx > 0 ? `, ${env}` : env }}</code>
          </p>

          <div class="flex flex-wrap gap-2">
            <Button type="submit" data-secret-save :disabled="pending || !keyConfigured">
              {{ editingName ? 'Save changes' : 'Save secret' }}
            </Button>
            <Button v-if="editingName" type="button" data-secret-cancel variant="outline" :disabled="pending" @click="resetForm">Cancel</Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <div v-if="query.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your secrets">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <Empty v-else-if="data && !secrets.length" data-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><KeyRound class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No saved secrets yet.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">Add an API token or login above so your agents and scheduled jobs can call scripts cleanly without seeing raw keys.</EmptyDescription>
      </EmptyHeader>
    </Empty>

    <ul v-else-if="secrets.length" class="flex flex-col gap-3">
      <li v-for="s in secrets" :key="s.name" :data-secret-row="s.name" class="flex flex-wrap items-start justify-between gap-3 rounded-2xl border bg-card p-4 shadow-soft">
        <div class="flex min-w-0 flex-1 flex-col gap-1.5">
          <div class="flex flex-wrap items-center gap-2">
            <span class="font-mono text-sm font-semibold text-card-foreground">{{ s.name }}</span>
            <Badge variant="outline">{{ s.kind === 'login' ? 'Login' : 'Token' }}</Badge>
            <Badge v-for="env in s.envVars" :key="env" variant="secondary" class="font-mono text-xs">{{ env }}</Badge>
          </div>
          <p v-if="s.username" data-secret-row-username class="text-xs text-muted-foreground">Username: {{ s.username }}</p>
          <p v-if="s.description" class="text-sm text-muted-foreground">{{ s.description }}</p>
        </div>
        <div class="flex shrink-0 gap-2">
          <Button type="button" variant="outline" size="sm" :data-secret-edit="s.name" :disabled="pending" @click="startEdit(s)">
            <Pencil class="size-3.5" />
            <span>Edit</span>
          </Button>
          <Button type="button" variant="destructive" size="sm" :data-secret-delete="s.name" :disabled="pending" @click="deleting = s">
            <Trash2 class="size-3.5" />
            <span>Delete</span>
          </Button>
        </div>
      </li>
    </ul>

    <Dialog :open="deleting !== null" @update:open="(open) => { if (!open) deleting = null }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle>Delete '{{ deleting?.name }}'?</DialogTitle>
          <DialogDescription>Commands and jobs referencing this secret will no longer have its value injected.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="deleting = null">Cancel</Button>
          <Button type="button" data-secret-confirm-delete variant="destructive" :disabled="remove.isPending.value" @click="deleting && remove.mutate(deleting.name)">Delete secret</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
