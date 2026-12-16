<script setup lang="ts">
import { useId } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Skeleton } from '@/shared/ui/skeleton'
import type { PluginListing } from '../integrationsApi'

defineProps<{
  plugins: PluginListing[]
  pending: boolean
  error: string | null
  loadError: string | null
  toggling: boolean
}>()

const emit = defineEmits<{
  toggle: [plugin: PluginListing]
}>()

const headingId = useId()
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-3">
    <div>
      <h2 :id="headingId" class="text-base font-semibold">Built-in modules</h2>
      <p class="text-sm text-muted-foreground">
        First-party modules are opt-in. Enable only the integrations your organization uses — disabled modules stay hidden from agent tools, OAuth apps, and personal connection screens.
      </p>
    </div>

    <p v-if="error" data-plugin-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ error }}
    </p>
    <p v-else-if="loadError" data-plugin-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <div v-if="pending" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true">
      <Skeleton v-for="n in 2" :key="n" class="h-12 w-full" />
    </div>

    <div v-else class="grid gap-3 md:grid-cols-2">
      <Card v-for="plugin in plugins" :key="plugin.id" :data-plugin="plugin.id" class="shadow-soft">
        <CardHeader class="flex flex-row items-start justify-between gap-3 space-y-0 pb-3">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-2">
              <CardTitle class="text-base">{{ plugin.name }}</CardTitle>
              <Badge v-if="plugin.category" variant="outline" :data-plugin-category="plugin.id">
                {{ plugin.category }}
              </Badge>
              <Badge :variant="plugin.enabled ? 'secondary' : 'outline'" :data-plugin-status="plugin.id">
                {{ plugin.enabled ? 'Enabled' : 'Disabled' }}
              </Badge>
            </div>
            <CardDescription class="mt-1">{{ plugin.description }}</CardDescription>
          </div>
          <Button
            type="button"
            size="sm"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            :variant="plugin.enabled ? 'outline' : 'default'"
            :disabled="toggling"
            :data-plugin-toggle="plugin.id"
            @click="emit('toggle', plugin)"
          >
            {{ plugin.enabled ? 'Disable' : 'Enable' }}
          </Button>
        </CardHeader>
        <CardContent class="flex flex-wrap gap-1.5 pt-0 text-xs text-muted-foreground">
          <Badge v-if="plugin.toolNames.length" variant="outline">
            {{ plugin.toolNames.length }} tool{{ plugin.toolNames.length === 1 ? '' : 's' }}
          </Badge>
          <Badge v-if="plugin.connectionKindIds.length" variant="outline">
            {{ plugin.connectionKindIds.join(', ') }} connection
          </Badge>
          <Badge v-if="plugin.oauthAppIds?.length" variant="outline">
            {{ plugin.oauthAppIds.join(', ') }} OAuth
          </Badge>
        </CardContent>
      </Card>
    </div>
  </section>
</template>
