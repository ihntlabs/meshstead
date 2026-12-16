<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { getGifs, saveGifs } from '../api'

const queryClient = useQueryClient()

const { data: setting, isPending, error: loadError } = useQuery({
  queryKey: keys.gifs.setting(),
  queryFn: getGifs,
})

const enabled = ref(false)
const apiKey = ref('')
const savedNote = ref<string | null>(null)
const actionError = ref<string | null>(null)

watch(setting, (s) => {
  if (!s) return
  enabled.value = s.enabled
  apiKey.value = ''
}, { immediate: true })

const keyPlaceholder = computed(() =>
  setting.value?.hasKey && setting.value.keyLast4
    ? `Saved (ending in ${setting.value.keyLast4}) — enter a new key to replace`
    : 'Enter your KLIPY app key',
)

const save = useMutation({
  mutationFn: async (nextEnabled: boolean) => {
    actionError.value = null
    savedNote.value = null
    return saveGifs({
      enabled: nextEnabled,
      apiKey: apiKey.value.trim() || null,
    })
  },
  onSuccess: async (res) => {
    apiKey.value = ''
    enabled.value = res.enabled
    savedNote.value = res.enabled ? 'KLIPY GIFs enabled.' : 'KLIPY GIFs turned off.'
    await queryClient.invalidateQueries({ queryKey: keys.gifs.root() })
  },
  onError: (err) => {
    actionError.value = err instanceof ApiError ? err.message : 'Could not save KLIPY GIF settings.'
  },
})

const canSave = computed(() => {
  if (save.isPending.value) return false
  if (!enabled.value) return true
  return Boolean(apiKey.value.trim() || setting.value?.hasKey)
})
</script>

<template>
  <Card>
    <CardHeader>
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div>
          <CardTitle>GIFs (KLIPY)</CardTitle>
          <CardDescription>
            Let members search and share GIFs from KLIPY in chat. Requires a KLIPY app key.
          </CardDescription>
        </div>
        <Badge :variant="setting?.enabled ? 'default' : 'secondary'">
          {{ setting?.enabled ? 'On' : 'Off' }}
        </Badge>
      </div>
    </CardHeader>
    <CardContent>
      <div v-if="isPending" class="flex flex-col gap-4" aria-busy="true">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
      </div>
      <p
        v-else-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        Could not load KLIPY GIF settings.
      </p>
      <FieldGroup v-else>
        <div class="flex items-center justify-between gap-3 rounded-lg border border-border/60 bg-background/40 px-3 py-2.5">
          <div class="space-y-0.5">
            <FieldLabel for="gifs-enabled">Enable KLIPY GIF picker</FieldLabel>
            <FieldDescription>Shows a GIF button in the chat composer for all members.</FieldDescription>
          </div>
          <Checkbox id="gifs-enabled" v-model="enabled" />
        </div>

        <Field>
          <FieldLabel for="klipy-app-key">KLIPY App Key</FieldLabel>
          <SecretInput
            id="klipy-app-key"
            v-model="apiKey"
            autocomplete="off"
            :placeholder="keyPlaceholder"
          />
          <FieldDescription>
            Stored encrypted for your organization and never exposed to members or agents.
          </FieldDescription>
        </Field>

        <p
          v-if="actionError"
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive"
        >
          {{ actionError }}
        </p>
        <p
          v-else-if="savedNote"
          role="status"
          class="rounded-xl border border-status-success/30 bg-status-success/10 px-3.5 py-2.5 text-sm text-status-success"
        >
          {{ savedNote }}
        </p>

        <div class="flex flex-wrap items-center gap-2">
          <Button type="button" :disabled="!canSave" @click="save.mutate(enabled)">
            {{ save.isPending.value ? 'Saving…' : 'Save' }}
          </Button>
          <Button
            v-if="setting?.enabled"
            type="button"
            variant="outline"
            :disabled="save.isPending.value"
            @click="save.mutate(false)"
          >
            Turn off
          </Button>
        </div>
      </FieldGroup>
    </CardContent>
  </Card>
</template>
