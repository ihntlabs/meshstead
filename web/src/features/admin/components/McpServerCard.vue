<script setup lang="ts">
import { ArrowRight, ChevronDown, ChevronRight, Pause, Play, RefreshCw, Trash2 } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import type { McpServerView } from '../integrationsApi'
import { authSummary, enabledToolCount, formatSyncTime, healthLabel, serverSubtitle, toolEffectLabel } from '../composables/useIntegrations'

const props = defineProps<{
  server: McpServerView
  busy: boolean
  toolsExpanded: boolean
}>()

const emit = defineEmits<{
  sync: [slug: string]
  reconnect: [slug: string]
  toggle: [server: McpServerView]
  edit: [server: McpServerView]
  delete: [server: McpServerView]
  toggleTools: [slug: string]
  toggleTool: [slug: string, remoteName: string, enabled: boolean]
  toggleAllTools: [slug: string, enabled: boolean]
}>()

const downgradedCount = computed(() => props.server.tools.filter((t) => t.downgradedFromDestructive).length)
</script>

<template>
  <Card :data-mcp-server="server.slug" class="shadow-soft">
    <CardHeader class="flex flex-col gap-3 pb-3 sm:flex-row sm:items-start sm:justify-between">
      <div class="min-w-0">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle class="text-base">{{ server.name }}</CardTitle>
          <Badge variant="outline" class="font-mono text-xs">{{ server.slug }}</Badge>
          <Badge variant="outline" :data-mcp-transport-badge="server.slug">
            {{ server.transport === 'stdio' ? 'Local stdio' : 'HTTP' }}
          </Badge>
          <Badge :variant="server.enabled ? 'secondary' : 'outline'" :data-mcp-status="server.slug">
            {{ server.enabled ? 'Active' : 'Paused' }}
          </Badge>
          <Badge
            v-if="server.trust === 'untrusted'"
            data-mcp-trust-badge="untrusted"
            variant="outline"
            class="border-status-warning/40 bg-status-warning/15 text-status-warning"
          >
            Untrusted · approval required
          </Badge>
          <Badge
            v-if="downgradedCount > 0"
            data-mcp-downgraded-summary
            variant="outline"
            class="border-status-warning/40 bg-status-warning/15 text-status-warning"
          >
            {{ downgradedCount }} downgraded destructive
          </Badge>
          <Badge
            v-if="server.health && server.health.status !== 'healthy'"
            :data-mcp-health-badge="server.slug"
            variant="outline"
            :class="server.health.status === 'open'
              ? 'border-destructive/40 bg-destructive/10 text-destructive'
              : 'border-status-warning/40 bg-status-warning/15 text-status-warning'"
          >
            {{ healthLabel(server.health) }}
          </Badge>
          <Badge variant="outline">{{ authSummary(server) }}</Badge>
        </div>
        <p class="mt-1 truncate font-mono text-xs text-muted-foreground">{{ serverSubtitle(server) }}</p>
        <p class="mt-1 text-xs text-muted-foreground">
          Last synced: {{ formatSyncTime(server.lastSyncedAt) }} ·
          <template v-if="enabledToolCount(server) < server.tools.length">
            {{ enabledToolCount(server) }} / {{ server.tools.length }} tools active
          </template>
          <template v-else>
            {{ server.tools.length }} tool{{ server.tools.length === 1 ? '' : 's' }}
          </template>
        </p>
        <p v-if="server.lastSyncError" role="alert" class="mt-2 rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-1.5 text-xs font-medium text-destructive">
          Sync error: {{ server.lastSyncError }}
        </p>
        <p
          v-if="server.health && server.health.status !== 'healthy' && server.health.lastError"
          role="alert"
          class="mt-2 rounded-lg border border-status-warning/40 bg-status-warning/15 px-3 py-1.5 text-xs font-medium text-status-warning"
        >
          Connection {{ healthLabel(server.health).toLowerCase() }}: {{ server.health.lastError }}
          <span v-if="server.health.nextRetryAt"> (next retry {{ formatSyncTime(server.health.nextRetryAt) }})</span>
        </p>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <Button
          type="button"
          size="sm"
          variant="outline"
          class="pointer-coarse:min-h-11"
          :disabled="busy"
          :data-mcp-sync="server.slug"
          @click="emit('sync', server.slug)"
        >
          <RefreshCw class="size-3.5" />
          Sync
        </Button>
        <Button
          v-if="server.health && server.health.status !== 'healthy'"
          type="button"
          size="sm"
          variant="outline"
          class="pointer-coarse:min-h-11"
          :disabled="busy"
          :data-mcp-reconnect="server.slug"
          @click="emit('reconnect', server.slug)"
        >
          Reconnect
        </Button>
        <Button
          type="button"
          size="sm"
          variant="outline"
          class="pointer-coarse:min-h-11"
          :disabled="busy"
          :data-mcp-toggle="server.slug"
          @click="emit('toggle', server)"
        >
          <Pause v-if="server.enabled" class="size-3.5" />
          <Play v-else class="size-3.5" />
          {{ server.enabled ? 'Pause' : 'Enable' }}
        </Button>
        <Button
          type="button"
          size="sm"
          variant="outline"
          class="pointer-coarse:min-h-11"
          :data-mcp-edit="server.slug"
          @click="emit('edit', server)"
        >
          Edit
        </Button>
        <Button
          type="button"
          size="sm"
          variant="outline"
          class="text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
          :disabled="busy"
          :data-mcp-delete="server.slug"
          @click="emit('delete', server)"
        >
          <Trash2 class="size-3.5" />
          Remove
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="server.tools.length" class="border-t pt-3">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <button
          type="button"
          class="flex items-center gap-1.5 text-left text-xs font-medium text-muted-foreground hover:text-foreground pointer-coarse:min-h-11"
          :data-mcp-tools-toggle="server.slug"
          @click="emit('toggleTools', server.slug)"
        >
          <ChevronDown v-if="toolsExpanded" class="size-3.5" />
          <ChevronRight v-else class="size-3.5" />
          {{ toolsExpanded ? 'Hide discovered tools' : `Show ${server.tools.length} discovered tool${server.tools.length === 1 ? '' : 's'}` }}
        </button>
        <div class="flex flex-wrap items-center gap-2">
          <template v-if="toolsExpanded">
            <Button
              type="button"
              size="sm"
              variant="ghost"
              class="h-7 px-2 text-xs pointer-coarse:min-h-11"
              :disabled="busy || enabledToolCount(server) === server.tools.length"
              :data-mcp-tools-enable-all="server.slug"
              @click="emit('toggleAllTools', server.slug, true)"
            >
              Enable all
            </Button>
            <Button
              type="button"
              size="sm"
              variant="ghost"
              class="h-7 px-2 text-xs pointer-coarse:min-h-11"
              :disabled="busy || enabledToolCount(server) === 0"
              :data-mcp-tools-disable-all="server.slug"
              @click="emit('toggleAllTools', server.slug, false)"
            >
              Disable all
            </Button>
          </template>
          <RouterLink
            to="/admin/agents"
            class="inline-flex items-center gap-1 text-xs font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline pointer-coarse:min-h-11"
          >
            Assign in Agents
            <ArrowRight class="size-3" />
          </RouterLink>
        </div>
      </div>

      <div v-if="toolsExpanded" class="mt-3 flex flex-col divide-y rounded-xl border bg-muted/20">
        <div
          v-for="tool in server.tools"
          :key="tool.toolName"
          :class="['flex items-start justify-between gap-3 px-3 py-2 text-xs', tool.enabled === false ? 'opacity-60' : '']"
          :data-mcp-tool-row="`${server.slug}:${tool.remoteName}`"
        >
          <div class="flex min-w-0 flex-1 flex-col gap-1">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-mono font-semibold text-foreground">{{ tool.toolName }}</span>
              <Badge variant="outline" class="text-[11px]">{{ toolEffectLabel(tool, server) }}</Badge>
              <span v-if="tool.readOnlyHint" data-mcp-tool-readonly class="text-[11px] font-medium text-muted-foreground">Read-only</span>
              <span v-if="tool.destructiveHint" data-mcp-tool-destructive class="text-[11px] font-medium text-destructive">Destructive</span>
              <Badge
                v-if="tool.downgradedFromDestructive"
                data-mcp-tool-downgraded
                variant="outline"
                class="border-status-warning/40 bg-status-warning/15 text-[11px] text-status-warning"
                title="Reported destructiveHint: true without a destructive verb in its name, so it runs as Write (standing approvals allowed) on this trusted server."
              >
                Downgraded: Destructive → Write
              </Badge>
              <Badge v-if="tool.uiResourceUri" data-mcp-tool-app variant="secondary" class="text-[11px]" :title="tool.uiResourceUri">
                MCP App
              </Badge>
              <span v-if="tool.remoteName !== tool.toolName" class="text-muted-foreground">({{ tool.remoteName }})</span>
            </div>
            <p v-if="tool.description" class="text-muted-foreground">{{ tool.description }}</p>
          </div>
          <Button
            type="button"
            role="switch"
            :aria-checked="tool.enabled !== false"
            size="sm"
            :variant="tool.enabled !== false ? 'secondary' : 'outline'"
            :disabled="busy"
            class="min-h-9 shrink-0 pointer-coarse:min-h-11"
            :data-mcp-tool-toggle="`${server.slug}:${tool.remoteName}`"
            @click="emit('toggleTool', server.slug, tool.remoteName, tool.enabled === false)"
          >
            {{ tool.enabled !== false ? 'Enabled' : 'Disabled' }}
          </Button>
        </div>
      </div>
    </CardContent>
  </Card>
</template>
