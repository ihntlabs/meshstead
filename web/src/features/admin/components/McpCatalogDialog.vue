<script setup lang="ts">
import { ExternalLink, Search, X } from '@lucide/vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { catalogReadiness, isLocalOrRawTcpStdio, safeDocsUrl } from '../composables/useIntegrations'
import type { McpRegistryEntry } from '../integrationsApi'

defineProps<{
  open: boolean
  items: McpRegistryEntry[]
  warning: string | null
  pending: boolean
  error: string | null
}>()

const emit = defineEmits<{
  close: []
  submit: []
  install: [entry: McpRegistryEntry]
}>()

const searchInput = defineModel<string>('searchInput', { required: true })
</script>

<template>
  <Card v-if="open" data-mcp-catalog class="border-primary/30 shadow-soft">
    <CardHeader class="pb-3">
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div>
          <CardTitle class="text-base">Browse MCP catalog</CardTitle>
          <CardDescription>
            Search curated servers and the official MCP Registry, then click Install to prefill setup.
          </CardDescription>
        </div>
        <Button type="button" size="sm" variant="ghost" aria-label="Close catalog" @click="emit('close')">
          <X class="size-4" />
        </Button>
      </div>
      <form class="mt-2 flex flex-wrap gap-2" @submit.prevent="emit('submit')">
        <Input
          v-model="searchInput"
          type="search"
          placeholder="Search registry (e.g. context7, playwright, github, sqlite)…"
          class="min-w-56 flex-1"
          data-mcp-catalog-search
        />
        <Button type="submit" size="sm" variant="secondary" data-mcp-catalog-submit>
          <Search class="size-3.5" />
          Search
        </Button>
      </form>
    </CardHeader>
    <CardContent class="flex flex-col gap-3">
      <p data-mcp-catalog-scope-note class="rounded-xl border bg-muted/30 px-3 py-2 text-xs text-muted-foreground">
        Sandboxed <code class="font-mono text-foreground">stdio</code> servers run inside isolated microVMs with HTTPS-only egress. Servers needing local files or raw-TCP databases (Postgres, MySQL, Redis, existing SQLite files) need a <span class="font-medium text-foreground">Remote HTTP</span> MCP container instead.
      </p>
      <p v-if="error" role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-medium text-destructive" data-mcp-catalog-error>
        {{ error }}
      </p>
      <p v-else-if="warning" class="rounded-xl border bg-muted/50 px-3 py-2 text-xs text-muted-foreground" data-mcp-catalog-warning>
        {{ warning }}
      </p>

      <div v-if="pending" class="flex flex-col gap-2" aria-busy="true">
        <Skeleton v-for="n in 3" :key="n" class="h-14 w-full" />
      </div>

      <p v-else-if="!items.length" class="py-4 text-center text-sm text-muted-foreground" data-mcp-catalog-empty>
        No matching MCP servers found. Try a broader query or paste a custom URL / command with Add MCP server.
      </p>

      <div v-else class="grid gap-2.5 sm:grid-cols-2">
        <div
          v-for="entry in items"
          :key="entry.id"
          :data-mcp-catalog-item="entry.slug"
          class="flex flex-col justify-between gap-2.5 rounded-xl border bg-card p-3"
        >
          <div class="flex flex-col gap-1">
            <div class="flex flex-wrap items-center gap-1.5">
              <span class="font-semibold">{{ entry.name }}</span>
              <Badge variant="outline" class="text-[11px]">
                {{ entry.transport === 'stdio' ? 'Sandboxed stdio' : 'HTTP' }}
              </Badge>
              <Badge :variant="catalogReadiness(entry).variant" class="text-[11px]" data-mcp-catalog-readiness>
                {{ catalogReadiness(entry).label }}
              </Badge>
              <Badge variant="secondary" class="text-[11px]">
                {{ entry.source === 'curated' ? 'Featured' : 'Registry' }}
              </Badge>
            </div>
            <p v-if="entry.description" class="line-clamp-2 text-xs text-muted-foreground">{{ entry.description }}</p>
            <p class="truncate font-mono text-[11px] text-muted-foreground">
              {{ entry.transport === 'stdio' ? [entry.command, ...entry.args].filter(Boolean).join(' ') : entry.url }}
            </p>
            <p v-if="entry.envKeys.length" class="text-[11px] text-muted-foreground">
              Config / env: <span class="font-mono">{{ entry.envKeys.join(', ') }}</span>
            </p>
            <p v-if="isLocalOrRawTcpStdio(entry)" data-mcp-catalog-compat-note class="text-[11px] font-medium text-notice-foreground">
              Local files or raw-TCP DBs need a Remote HTTP server (sandbox has HTTPS-only egress and no host disk).
            </p>
          </div>
          <div class="flex items-center justify-between gap-2">
            <span class="flex items-center gap-2 font-mono text-[11px] text-muted-foreground">
              <span>mcp_{{ entry.slug }}_*</span>
              <a
                v-if="safeDocsUrl(entry)"
                :href="safeDocsUrl(entry)!"
                target="_blank"
                rel="noopener noreferrer"
                class="inline-flex items-center gap-0.5 font-sans font-medium text-foreground underline-offset-4 hover:underline"
                data-mcp-catalog-docs
              >
                Docs
                <ExternalLink class="size-3" />
              </a>
            </span>
            <Button type="button" size="sm" data-mcp-catalog-install @click="emit('install', entry)">
              Install
            </Button>
          </div>
        </div>
      </div>
    </CardContent>
  </Card>
</template>
