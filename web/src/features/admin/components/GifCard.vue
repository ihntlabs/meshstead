<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { getGifs, saveGifs } from '../api'

const queryClient = useQueryClient()

const { data: setting, isPending, error: loadError } = useQuery({
  queryKey: keys.gifs.setting(),
  queryFn: getGifs,
})

const isEnabled = computed(() => Boolean(setting.value?.enabled))
const expanded = ref(false)
const apiKey = ref('')
const actionError = ref<string | null>(null)

watch(
  setting,
  (s) => {
    if (!s) return
    apiKey.value = ''
  },
  { immediate: true },
)

const keyPlaceholder = computed(() =>
  setting.value?.hasKey && setting.value.keyLast4
    ? `Saved (ending in ${setting.value.keyLast4}) — enter a new key to replace`
    : 'Enter your KLIPY app key',
)

const summaryLine = computed(() => {
  const s = setting.value
  if (!s || !s.enabled) return 'Let members search and share GIFs from KLIPY in chat. Requires a KLIPY app key.'
  return `KLIPY GIF picker${s.keyLast4 ? ` · Key •••• ${s.keyLast4}` : s.hasKey ? ' · Key saved' : ''}`
})

function toggleExpanded() {
  actionError.value = null
  apiKey.value = ''
  expanded.value = !expanded.value
}

function cancelEdit() {
  actionError.value = null
  apiKey.value = ''
  expanded.value = false
}

const save = useMutation({
  mutationFn: async (nextEnabled: boolean) => {
    actionError.value = null
    return saveGifs({
      enabled: nextEnabled,
      apiKey: nextEnabled ? apiKey.value.trim() || null : null,
    })
  },
  onSuccess: async (res) => {
    apiKey.value = ''
    expanded.value = false
    toast.success(res.enabled ? 'KLIPY GIFs enabled.' : 'KLIPY GIFs turned off.')
    await queryClient.invalidateQueries({ queryKey: keys.gifs.root() })
  },
  onError: (err) => {
    actionError.value = err instanceof ApiError ? err.message : 'Could not save KLIPY GIF settings.'
  },
})

const canSave = computed(() => {
  if (save.isPending.value) return false
  return Boolean(apiKey.value.trim() || setting.value?.hasKey)
})
</script>

<template>
  <Card data-capability-card="gifs">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>GIFs (KLIPY)</CardTitle>
          <Badge v-if="setting" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>
          {{ summaryLine }}
        </CardDescription>
      </div>
      <div v-if="setting && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button
          v-if="isEnabled"
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="save.isPending.value"
          @click="save.mutate(false)"
        >
          Turn off
        </Button>
        <Button
          type="button"
          :variant="expanded ? 'secondary' : 'outline'"
          size="sm"
          data-capability-configure
          class="pointer-coarse:min-h-11"
          :aria-expanded="expanded"
          :disabled="save.isPending.value"
          @click="toggleExpanded"
        >
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="isPending || loadError || expanded" :class="expanded && !isPending && !loadError ? 'border-t pt-5' : undefined">
      <div v-if="isPending" class="flex flex-col gap-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <p
        v-else-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        Could not load KLIPY GIF settings.
      </p>
      <form v-else @submit.prevent="save.mutate(true)">
        <FieldGroup>
          <Field>
            <FieldLabel for="klipy-app-key">KLIPY App Key</FieldLabel>
            <SecretInput
              id="klipy-app-key"
              v-model="apiKey"
              autocomplete="off"
              :placeholder="keyPlaceholder"
            />
            <FieldDescription>
              Stored encrypted for your organization and never exposed to members or agents. Shows a GIF button in the chat composer for all members once enabled.
            </FieldDescription>
          </Field>

          <p
            v-if="actionError"
            role="alert"
            class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive"
          >
            {{ actionError }}
          </p>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="!canSave">
              {{ save.isPending.value ? 'Saving…' : isEnabled ? 'Save' : 'Enable & save' }}
            </Button>
            <Button
              v-if="isEnabled"
              type="button"
              variant="outline"
              class="pointer-coarse:min-h-11"
              :disabled="save.isPending.value"
              @click="save.mutate(false)"
            >
              Turn off
            </Button>
            <Button
              type="button"
              variant="ghost"
              class="pointer-coarse:min-h-11"
              :disabled="save.isPending.value"
              @click="cancelEdit"
            >
              Cancel
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
