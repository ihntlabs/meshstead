<script setup lang="ts">
import { ArrowRight, Code2, ExternalLink, HelpCircle, Plug, Plus, Search } from '@lucide/vue'
import { computed, inject, useId } from 'vue'
import { RouterLink } from 'vue-router'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import { integrationsKey, safeDocsUrl } from '../composables/useIntegrations'
import McpCatalogDialog from './McpCatalogDialog.vue'
import McpServerCard from './McpServerCard.vue'
import McpServerFormDialog from './McpServerFormDialog.vue'

const {
  mcpServers,
  mcpPending,
  mcpLoadError,
  mcpError,
  mcpErrorHint,
  guideOpen,
  lastSavedBanner,
  formOpen,
  isMcpBusy,
  confirmDelete,
  selectedCatalogEntry,
  catalogOpen,
  catalogSearchInput,
  catalogItems,
  catalogWarning,
  catalogPending,
  catalogError,
  toggleCatalog,
  submitCatalogSearch,
  openFromCatalog,
  openCreate,
  openEdit,
  runSyncMcp,
  runToggleMcp,
  runToggleMcpTool,
  runToggleAllMcpTools,
  runReconnectMcp,
  runRemoveMcp,
  toggleToolsExpanded,
  isToolsExpanded,
} = inject(integrationsKey)!

const headingId = useId()

const confirmDeleteOpen = computed({
  get: () => confirmDelete.value !== null,
  set: (value: boolean) => {
    if (!value) confirmDelete.value = null
  },
})

const confirmDeleteDescription = computed(() =>
  confirmDelete.value
    ? `Remove ${confirmDelete.value.name} (${confirmDelete.value.slug}) and its stored credentials? Agents configured with its tools will no longer be offered them.`
    : '',
)
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-3">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="max-w-2xl">
        <h2 :id="headingId" class="text-base font-semibold">MCP servers</h2>
        <p class="text-sm text-muted-foreground">
          Connect remote Streamable HTTP MCP endpoints or run <code class="font-mono text-foreground">npx</code> / <code class="font-mono text-foreground">uvx</code> <code class="font-mono text-foreground">stdio</code> MCP packages inside an isolated microVM sandbox.
        </p>
        <button
          type="button"
          class="mt-1.5 inline-flex items-center gap-1.5 text-xs font-medium text-muted-foreground underline-offset-4 hover:text-foreground hover:underline pointer-coarse:min-h-11"
          :aria-expanded="guideOpen"
          data-mcp-guide-toggle
          @click="guideOpen = !guideOpen"
        >
          <HelpCircle class="size-3.5" />
          {{ guideOpen ? 'Hide setup guide' : 'How to connect an MCP server' }}
        </button>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button type="button" variant="ghost" class="pointer-coarse:min-h-11" data-mcp-import-json @click="openCreate(undefined, true)">
          <Code2 class="size-4" />
          Import JSON
        </Button>
        <Button type="button" variant="outline" class="pointer-coarse:min-h-11" data-mcp-catalog-toggle :aria-expanded="catalogOpen" @click="toggleCatalog">
          <Search class="size-4" />
          {{ catalogOpen ? 'Close catalog' : 'Browse catalog' }}
        </Button>
        <Button type="button" class="pointer-coarse:min-h-11" data-add-mcp @click="openCreate()">
          <Plus class="size-4" />
          Add server
        </Button>
      </div>
    </div>

    <McpCatalogDialog
      v-model:search-input="catalogSearchInput"
      :open="catalogOpen"
      :items="catalogItems"
      :warning="catalogWarning"
      :pending="catalogPending"
      :error="catalogError"
      @close="catalogOpen = false"
      @submit="submitCatalogSearch"
      @install="openFromCatalog"
    />

    <McpServerFormDialog />

    <div v-if="guideOpen" data-mcp-guide class="rounded-2xl border bg-muted/30 px-4 py-3 text-xs leading-relaxed text-muted-foreground">
      <ol class="flex list-decimal flex-col gap-1.5 pl-4">
        <li>
          <span class="font-medium text-foreground">Remote HTTP or Local command (<code class="font-mono">stdio</code>):</span>
          Choose <span class="font-medium text-foreground">Remote HTTP</span> for hosted <code class="font-mono">https://</code> or LAN <code class="font-mono">http://</code> MCP servers, or <span class="font-medium text-foreground">Local command (stdio)</span> to run <code class="font-mono">npx</code>/<code class="font-mono">uvx</code> packages inside an isolated Firecracker microVM.
        </li>
        <li>
          <span class="font-medium text-foreground">Sealed credentials:</span>
          API tokens and environment variables are encrypted at rest and scrubbed automatically from agent output and logs.
        </li>
        <li>
          <span class="font-medium text-foreground">Enable on an agent:</span>
          Once saved, go to <RouterLink to="/admin/agents" class="font-medium text-foreground underline">Agents &amp; Models → Agents</RouterLink> and turn on tools under <span class="font-medium text-foreground">MCP: &lt;Server&gt;</span>.
        </li>
      </ol>
    </div>

    <div
      v-if="lastSavedBanner"
      data-mcp-next-step
      class="flex flex-wrap items-center justify-between gap-3 rounded-2xl border border-primary/30 bg-primary/5 px-4 py-3 text-sm"
    >
      <div>
        <span class="font-semibold">Connected {{ lastSavedBanner.name }}</span>
        <span class="text-muted-foreground">
          ({{ lastSavedBanner.count }} tool{{ lastSavedBanner.count === 1 ? '' : 's' }} discovered). Next: choose which agents can use them.
        </span>
      </div>
      <div class="flex items-center gap-2">
        <Button as-child size="sm" variant="default" class="pointer-coarse:min-h-11">
          <RouterLink to="/admin/agents" data-mcp-go-agents>
            Go to Agents
            <ArrowRight class="size-3.5" />
          </RouterLink>
        </Button>
        <Button type="button" size="sm" variant="ghost" class="pointer-coarse:min-h-11" @click="lastSavedBanner = null">Dismiss</Button>
      </div>
    </div>

    <div v-if="mcpError && !formOpen" data-mcp-error role="alert" class="flex flex-col gap-1.5 rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm text-destructive">
      <p class="font-semibold">{{ mcpError }}</p>
      <p v-if="mcpErrorHint" data-mcp-error-hint class="text-xs font-normal text-foreground">
        {{ mcpErrorHint }}
      </p>
      <a
        v-if="safeDocsUrl(selectedCatalogEntry)"
        :href="safeDocsUrl(selectedCatalogEntry)!"
        target="_blank"
        rel="noopener noreferrer"
        class="inline-flex w-fit items-center gap-1 text-xs font-medium text-foreground underline underline-offset-4"
      >
        Check server documentation
        <ExternalLink class="size-3" />
      </a>
    </div>
    <p v-else-if="mcpLoadError" data-mcp-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ mcpLoadError }}
    </p>

    <div v-if="mcpPending" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true">
      <Skeleton v-for="n in 2" :key="n" class="h-16 w-full" />
    </div>

    <Empty v-else-if="!mcpServers.length" class="rounded-2xl border border-solid bg-card px-6 py-10 shadow-soft">
      <EmptyHeader class="max-w-lg">
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Plug class="size-5" /></EmptyMedia>
        <EmptyTitle data-mcp-empty class="font-serif text-lg font-semibold text-foreground">No MCP servers connected yet</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Connect any remote HTTP MCP server or run community <code class="font-mono text-foreground">npx</code>/<code class="font-mono text-foreground">uvx</code> packages inside an isolated microVM sandbox.
        </EmptyDescription>
      </EmptyHeader>
      <div class="mt-4 flex flex-wrap items-center justify-center gap-2">
        <Button type="button" class="pointer-coarse:min-h-11" data-add-mcp-empty @click="openCreate()">
          <Plus class="size-4" />
          Add server
        </Button>
      </div>
    </Empty>

    <div v-else class="flex flex-col gap-3">
      <McpServerCard
        v-for="server in mcpServers"
        :key="server.slug"
        :server="server"
        :busy="isMcpBusy"
        :tools-expanded="isToolsExpanded(server.slug)"
        @sync="runSyncMcp"
        @reconnect="runReconnectMcp"
        @toggle="runToggleMcp"
        @edit="openEdit"
        @delete="confirmDelete = $event"
        @toggle-tools="toggleToolsExpanded"
        @toggle-tool="runToggleMcpTool"
        @toggle-all-tools="runToggleAllMcpTools"
      />
    </div>

    <ConfirmDialog
      v-model:open="confirmDeleteOpen"
      title="Remove MCP server?"
      :description="confirmDeleteDescription"
      confirm-label="Remove"
      confirming-label="Removing…"
      variant="destructive"
      :busy="isMcpBusy"
      @confirm="confirmDelete && runRemoveMcp(confirmDelete.slug)"
    />
  </section>
</template>
