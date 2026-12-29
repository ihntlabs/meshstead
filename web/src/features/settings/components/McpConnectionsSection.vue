<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { ExternalLink, Plug, Unlink } from '@lucide/vue'
import { computed, ref, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Skeleton } from '@/shared/ui/skeleton'
import { disconnectMcpOAuth, listMyMcpOAuth, startMcpOAuth, type McpOAuthConnectionView } from '../oauthApi'

const queryClient = useQueryClient()

const mcpOAuthQuery = useQuery(
  {
    queryKey: keys.connections.mcpOAuth(),
    queryFn: listMyMcpOAuth,
  },
  queryClient,
)

const items = computed(() => mcpOAuthQuery.data.value ?? [])
const loadError = computed(() =>
  mcpOAuthQuery.error.value
    ? (mcpOAuthQuery.error.value instanceof ApiError ? mcpOAuthQuery.error.value.message : 'Could not load MCP OAuth connections.')
    : null,
)
const startingSlug = ref<string | null>(null)

const confirmingDisconnect = shallowRef<McpOAuthConnectionView | null>(null)

const disconnectMutation = useMutation(
  {
    mutationFn: (slug: string) => disconnectMcpOAuth(slug),
    onSuccess: async (_res, slug) => {
      confirmingDisconnect.value = null
      await queryClient.invalidateQueries({ queryKey: keys.connections.mcpOAuth() })
      toast.success(`Disconnected ${slug}.`)
    },
    onError: (err) => {
      confirmingDisconnect.value = null
      toast.error(err instanceof ApiError ? err.message : 'Could not disconnect MCP OAuth connection.')
    },
  },
  queryClient,
)

async function handleConnect(item: McpOAuthConnectionView) {
  startingSlug.value = item.slug
  try {
    const res = await startMcpOAuth(item.slug)
    window.location.assign(res.authorizeUrl)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : `Could not start OAuth for ${item.name}.`)
    startingSlug.value = null
  }
}

function formatDate(iso: string | null) {
  if (!iso) return null
  return new Date(iso).toLocaleString()
}

const disconnectDialogDescription = computed(() =>
  confirmingDisconnect.value?.supportsUpstreamRevocation
    ? "Your saved OAuth tokens will be deleted, Meshstead will revoke this grant with the MCP server's authorization server, and agents will stop accessing it in your private chats until you reconnect."
    : "Your saved OAuth tokens will be removed from Meshstead and agents will stop accessing this MCP server in your private chats until you reconnect. This server does not advertise an OAuth revocation endpoint, so revoke the app in the provider's account settings if you want to cancel upstream access.",
)
</script>

<template>
  <section v-if="mcpOAuthQuery.isPending.value || loadError || items.length > 0" class="flex flex-col gap-3" data-mcp-oauth-section>
    <h2 class="font-serif text-base font-semibold tracking-[-0.01em] text-muted-foreground">MCP servers (OAuth 2.1)</h2>

    <p v-if="loadError" data-mcp-oauth-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <div
      v-if="mcpOAuthQuery.isPending.value"
      data-mcp-oauth-loading
      class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft"
      aria-busy="true"
      aria-label="Loading MCP server connections"
    >
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <template v-else>
      <Card v-for="item in items" :key="item.slug" :data-mcp-oauth-card="item.slug" class="shadow-soft">
      <CardHeader class="flex flex-col gap-2 pb-3 sm:flex-row sm:items-start sm:justify-between">
        <div class="min-w-0">
          <div class="flex flex-wrap items-center gap-2">
            <CardTitle class="text-base">{{ item.name }}</CardTitle>
            <Badge
              v-if="item.reconnectRequired === true"
              variant="outline"
              data-reconnect-required
              class="border-status-warning/40 bg-status-warning/15 text-status-warning"
              :data-mcp-oauth-status="item.slug"
            >
              Reconnect required
            </Badge>
            <Badge
              v-else-if="item.needsReconnect"
              variant="outline"
              class="border-status-warning/40 bg-status-warning/15 text-status-warning"
              :data-mcp-oauth-status="item.slug"
            >
              Needs reconnect
            </Badge>
            <Badge
              v-else-if="item.connected"
              variant="secondary"
              :data-mcp-oauth-status="item.slug"
            >
              Connected
            </Badge>
            <Badge
              v-else
              variant="outline"
              :data-mcp-oauth-status="item.slug"
            >
              Not connected
            </Badge>
          </div>
          <CardDescription class="mt-1 truncate font-mono text-xs">{{ item.url }}</CardDescription>
        </div>

        <div class="flex flex-wrap items-center gap-2">
          <Button
            type="button"
            size="sm"
            class="min-h-9 pointer-coarse:min-h-11"
            :variant="item.connected && !item.needsReconnect && item.reconnectRequired !== true ? 'outline' : 'default'"
            :disabled="!item.ready || startingSlug === item.slug || disconnectMutation.isPending.value"
            :data-mcp-oauth-connect="item.slug"
            @click="handleConnect(item)"
          >
            <ExternalLink v-if="!item.connected || item.needsReconnect || item.reconnectRequired === true" class="size-3.5" />
            <Plug v-else class="size-3.5" />
            {{
              startingSlug === item.slug
                ? 'Redirecting…'
                : item.needsReconnect || item.reconnectRequired === true || item.connected
                  ? 'Reconnect'
                  : 'Connect'
            }}
          </Button>
          <Button
            v-if="item.connected"
            type="button"
            size="sm"
            variant="outline"
            class="min-h-9 pointer-coarse:min-h-11"
            :disabled="disconnectMutation.isPending.value"
            :data-mcp-oauth-disconnect="item.slug"
            @click="confirmingDisconnect = item"
          >
            <Unlink class="size-3.5" />
            Disconnect
          </Button>
        </div>
      </CardHeader>

      <CardContent class="flex flex-col gap-1 border-t pt-3 text-xs text-muted-foreground">
        <p
          v-if="(item.reconnectRequired === true || item.needsReconnect) && item.lastRefreshError"
          data-refresh-error
          role="status"
          class="font-medium text-status-warning"
        >
          {{ item.lastRefreshError }}
        </p>
        <p>Used only in your private 1-on-1 chats and personal jobs (never shared rooms).</p>
        <p v-if="!item.ready" class="font-medium text-status-warning">
          An administrator still needs to configure or register an OAuth Client ID for this server.
        </p>
        <p v-if="item.grantedScopes">Scopes: <span class="font-mono text-foreground">{{ item.grantedScopes }}</span></p>
        <p v-if="item.connectedAt">
          Connected {{ formatDate(item.connectedAt) }}
          <span v-if="item.accessTokenExpiresAt"> · Token expires {{ formatDate(item.accessTokenExpiresAt) }}</span>
        </p>
      </CardContent>
    </Card>
    </template>

    <ConfirmDialog
      :open="confirmingDisconnect !== null"
      :title="`Disconnect ${confirmingDisconnect?.name ?? 'MCP server'}?`"
      :description="disconnectDialogDescription"
      confirm-label="Disconnect"
      confirming-label="Disconnecting…"
      confirm-test-id="confirm-disconnect-mcp-oauth"
      :busy="disconnectMutation.isPending.value"
      @update:open="(open) => { if (!open) confirmingDisconnect = null }"
      @confirm="confirmingDisconnect && disconnectMutation.mutate(confirmingDisconnect.slug)"
    />
  </section>
</template>
