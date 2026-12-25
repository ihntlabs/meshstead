<script setup lang="ts">
import { Globe, ShieldAlert } from '@lucide/vue'
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import type { OriginStatusView } from '../api'

const props = withDefaults(defineProps<{
  origin: OriginStatusView
  isSecureContext?: boolean
}>(), {
  isSecureContext: undefined,
})

const effectiveSecureContext = computed(() => {
  if (props.isSecureContext !== undefined) return props.isSecureContext
  return typeof window !== 'undefined' ? window.isSecureContext : true
})

const schemeBadge = computed(() => {
  if (props.origin.isHttps) return 'HTTPS'
  try {
    const host = new URL(props.origin.publicUrl).hostname.toLowerCase()
    if (host === 'localhost' || host.endsWith('.localhost') || host === '127.0.0.1' || host === '::1') {
      return 'Localhost'
    }
  } catch {
    // ignore malformed URL
  }
  return 'Plain HTTP'
})
</script>

<template>
  <section
    class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:p-5"
    aria-label="Origin, HTTPS and previews"
    data-origin-status
  >
    <div class="flex items-start gap-3.5">
      <span class="grid size-11 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
        <Globe class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-2">
        <h2 class="text-sm font-semibold text-card-foreground">Origin, HTTPS &amp; previews</h2>
        <dl class="grid gap-1.5 text-sm">
          <div class="flex flex-wrap items-center gap-2">
            <dt class="text-muted-foreground">Public URL:</dt>
            <dd class="flex flex-wrap items-center gap-2 font-mono text-xs text-card-foreground" data-origin-public-url>
              <span>{{ origin.publicUrl }}</span>
              <Badge variant="secondary">{{ schemeBadge }}</Badge>
            </dd>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <dt class="text-muted-foreground">Live workspace previews:</dt>
            <dd class="text-card-foreground" data-origin-preview>
              <code v-if="origin.previewEnabled && origin.previewOrigin" class="font-mono text-xs">{{ origin.previewOrigin }}</code>
              <span v-else class="text-muted-foreground">
                Off (auto-enabled on localhost; set <code class="font-mono text-xs">Meshstead:Preview:PublicUrl</code> for other hosts)
              </span>
            </dd>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <dt class="text-muted-foreground">Meshstead Apps:</dt>
            <dd class="text-muted-foreground" data-origin-apps>
              Sandboxed <code class="font-mono text-xs">srcdoc</code> (works on localhost, LAN IPs, and HTTPS with no extra DNS)
            </dd>
          </div>
        </dl>
      </div>
    </div>

    <div
      v-if="!effectiveSecureContext"
      role="status"
      class="flex items-start gap-3 rounded-xl border border-notice-border bg-notice px-3.5 py-2.5 text-sm text-notice-foreground"
      data-insecure-context-notice
    >
      <ShieldAlert class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
      <p class="min-w-0 leading-relaxed">
        You opened Meshstead over plain HTTP on a non-localhost address, so browsers block passkeys, voice/microphone input, and clipboard copy.
        Password sign-in, chat, and Meshstead Apps (<code class="font-mono text-xs">srcdoc</code>) still work normally.
        For trusted HTTPS on laptops and phones, run <code class="font-mono text-xs">tailscale serve --bg &lt;port&gt;</code> or set up Caddy HTTPS (<code class="font-mono text-xs">deploy/setup.sh --domain</code>) as described in the Homelab &amp; Tailscale HTTPS guide.
      </p>
    </div>

    <p
      v-else-if="!origin.previewEnabled"
      class="text-xs leading-relaxed text-muted-foreground"
      data-preview-disabled-hint
    >
      Live workspace previews require a separate preview origin (<code class="font-mono text-xs">Meshstead:Preview:PublicUrl</code> or <code class="font-mono text-xs">deploy/setup.sh --preview-domain</code>).
      Sandbox screenshots and Meshstead Apps continue to work without one.
    </p>
  </section>
</template>
