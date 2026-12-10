<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { getAdminOrg, renameAdminOrg } from '../api'

const queryClient = useQueryClient()
const session = useSession()

const query = useQuery({ queryKey: keys.adminOrg.detail(), queryFn: getAdminOrg })

const name = shallowRef('')
const saveError = shallowRef<string | null>(null)
const hydrated = shallowRef(false)

watch(
  () => query.data.value,
  (v) => {
    if (!v || hydrated.value) return
    hydrated.value = true
    name.value = v.name
  },
  { immediate: true },
)

const renameMutation = useMutation({
  mutationFn: (nextName: string) => renameAdminOrg(nextName),
  onMutate: () => {
    saveError.value = null
  },
  onSuccess: (updated) => {
    name.value = updated.name
    if (session.me) {
      session.me = { ...session.me, orgName: updated.name }
    }
    toast.success(`Saved ${nouns.org} name.`)
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : `Could not rename ${nouns.org}.`
    saveError.value = message
    toast.error(message)
  },
})

const loadError = computed(() =>
  query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : `Could not load ${nouns.org} settings.`) : null,
)

const canSave = computed(() => {
  const trimmed = name.value.trim()
  return trimmed.length > 0 && !renameMutation.isPending.value
})

function submit() {
  const trimmed = name.value.trim()
  if (!trimmed) return
  renameMutation.mutate(trimmed)
}
</script>

<template>
  <div class="flex flex-col gap-6">
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <Card>
      <CardHeader>
        <CardTitle>Organization settings</CardTitle>
        <CardDescription>Update the display name for your {{ nouns.org }}.</CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading organization settings">
          <Skeleton class="h-10 w-full rounded-xl" />
          <Skeleton class="h-10 w-32 rounded-xl" />
        </div>
        <form v-else @submit.prevent="submit">
          <FieldGroup>
            <p v-if="saveError" data-save-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
              {{ saveError }}
            </p>
            <Field>
              <FieldLabel for="org-name">Organization name</FieldLabel>
              <Input id="org-name" v-model="name" maxlength="100" required />
            </Field>
            <Button type="submit" size="lg" class="self-start" :disabled="!canSave">
              {{ renameMutation.isPending.value ? 'Saving…' : 'Save name' }}
            </Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>
  </div>
</template>
