<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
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
    void useChat().loadGifStatus(true)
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
  <Card class="glass">
    <CardHeader>
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div>
          <CardTitle class="text-base">GIFs (KLIPY)</CardTitle>
          <CardDescription>
            Let members search and share GIFs from KLIPY in chat. Requires a KLIPY app key.
          </CardDescription>
        </div>
        <Badge :variant="setting?.enabled ? 'default' : 'secondary'">
          {{ setting?.enabled ? 'On' : 'Off' }}
        </Badge>
      </div>
    </CardHeader>
    <CardContent class="space-y-4">
      <p v-if="isPending" class="text-sm text-muted-foreground">Loading KLIPY GIF settings…</p>
      <p v-else-if="loadError" class="text-sm text-destructive">Could not load KLIPY GIF settings.</p>
      <template v-else>
        <div class="flex items-center justify-between gap-3 rounded-lg border border-border/60 bg-background/40 px-3 py-2.5">
          <div class="space-y-0.5">
            <Label for="gifs-enabled" class="text-sm font-medium">Enable KLIPY GIF picker</Label>
            <p class="text-xs text-muted-foreground">Shows a GIF button in the chat composer for all members.</p>
          </div>
          <Checkbox id="gifs-enabled" v-model="enabled" />
        </div>

        <div class="space-y-1.5">
          <Label for="klipy-app-key">KLIPY App Key</Label>
          <Input
            id="klipy-app-key"
            v-model="apiKey"
            type="password"
            autocomplete="off"
            :placeholder="keyPlaceholder"
          />
          <p class="text-xs text-muted-foreground">
            Stored encrypted for your organization and never exposed to members or agents.
          </p>
        </div>

        <p v-if="actionError" class="text-sm text-destructive">{{ actionError }}</p>
        <p v-else-if="savedNote" class="text-sm text-emerald-600 dark:text-emerald-400">{{ savedNote }}</p>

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
      </template>
    </CardContent>
  </Card>
</template>
