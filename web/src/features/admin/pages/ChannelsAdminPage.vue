<script setup lang="ts">
import { Send, Trash2 } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { deleteAdminTelegramChannel, getAdminTelegramChannel, saveAdminTelegramChannel } from '../api'
import AdminPage from '../components/AdminPage.vue'

const queryClient = useQueryClient()
const telegramQuery = useQuery({ queryKey: keys.channels.adminTelegram(), queryFn: getAdminTelegramChannel })
const status = computed(() => telegramQuery.data.value)

const botToken = ref('')
const error = ref<string | null>(null)

const statusBadge = computed(() => {
  if (!status.value) return null
  if (status.value.enabled && status.value.botHandle) return `Connected · @${status.value.botHandle}`
  if (status.value.enabled) return 'Enabled'
  if (status.value.tokenSet) return 'Paused'
  return 'Not set up'
})

const saveMutation = useMutation({
  mutationFn: async (enabled: boolean) => {
    error.value = null
    const trimmed = botToken.value.trim()
    await saveAdminTelegramChannel({
      enabled,
      botToken: trimmed.length > 0 ? trimmed : null,
    })
    botToken.value = ''
    toast.success(enabled ? 'Telegram bot saved and enabled.' : 'Telegram bot paused.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not save Telegram bot settings.'
  },
})

const removeMutation = useMutation({
  mutationFn: async () => {
    error.value = null
    await deleteAdminTelegramChannel()
    botToken.value = ''
    toast.success('Telegram bot configuration removed.')
  },
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.channels.root() }),
  onError: (e) => {
    error.value = e instanceof ApiError ? e.message : 'Could not remove Telegram bot configuration.'
  },
})

const busy = computed(() => saveMutation.isPending.value || removeMutation.isPending.value)

const loadError = computed(() => {
  const e = telegramQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Channel settings could not be loaded.'
})
</script>

<template>
  <AdminPage
    title="Channels"
    description="Connect messaging channels so people in your organization can chat with agents and handle notifications outside the browser."
  >
    <p v-if="loadError || error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error ?? loadError }}
    </p>

    <div v-if="telegramQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading channel settings">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 18}%` }" />
    </div>

    <Card v-else-if="status" data-telegram-admin>
      <CardHeader>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle class="flex items-center gap-2">
            <Send class="size-4" />
            <span>Telegram bot</span>
          </CardTitle>
          <Badge v-if="statusBadge" data-telegram-status :variant="status.enabled ? 'default' : 'secondary'">
            {{ statusBadge }}
          </Badge>
        </div>
        <CardDescription>
          Create a bot with <span class="font-mono">@BotFather</span> on Telegram (<span class="font-mono">/newbot</span>), paste the bot token below, and people can link their own Telegram accounts under Settings -> Notifications.
        </CardDescription>
      </CardHeader>
      <CardContent class="flex flex-col gap-4">
        <form class="flex flex-col gap-3" @submit.prevent="saveMutation.mutate(true)">
          <div class="flex flex-col gap-1.5">
            <Label for="telegram-bot-token">Bot token</Label>
            <Input
              id="telegram-bot-token"
              v-model="botToken"
              type="password"
              autocomplete="off"
              :placeholder="status.tokenSet ? `Saved (••••${status.tokenLast4 ?? ''}) — enter a new token to replace` : '123456789:AAH...'"
              :disabled="busy"
            />
          </div>

          <p class="text-xs text-muted-foreground" data-linked-count>
            Linked people: {{ status.linkedCount }}
            <span v-if="status.enabled"> · Polling {{ status.running ? 'active' : 'starting' }}</span>
          </p>

          <div class="flex flex-wrap gap-2">
            <Button
              data-telegram-enable
              type="submit"
              :disabled="busy || (!status.tokenSet && !botToken.trim())"
            >
              {{ status.enabled ? 'Save changes' : 'Enable & Save' }}
            </Button>

            <Button
              v-if="status.enabled"
              data-telegram-pause
              type="button"
              variant="outline"
              :disabled="busy"
              @click="saveMutation.mutate(false)"
            >
              Pause
            </Button>

            <Button
              v-if="status.tokenSet"
              data-telegram-remove
              type="button"
              variant="outline"
              :disabled="busy"
              @click="removeMutation.mutate()"
            >
              <Trash2 class="size-3.5" />
              <span>Remove</span>
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>
  </AdminPage>
</template>
