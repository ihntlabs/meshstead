<script setup lang="ts">
import { Check, ChevronRight, Copy, ExternalLink, Laptop, Pause, Pencil, Play, Plus, RefreshCw, ShieldAlert, Trash2 } from '@lucide/vue'
import { useClipboard, useIntervalFn, useTimestamp } from '@vueuse/core'
import { computed, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { useDevices } from '../composables/useDevices'
import type { UserDeviceView } from '../devicesApi'

const {
  query,
  allowPersonalDevices,
  devices,
  loadError,
  suggestedName,
  pairError,
  activePairCode,
  pairDeepLink,
  copied,
  editingDevice,
  renameDraft,
  renameError,
  confirmingRevoke,
  generatePairCode,
  saveRename,
  confirmRevoke,
  togglePause,
  startRename,
  submitRename,
  copyCommand,
} = useDevices()

const deviceNameInputId = useId()
const renameInputId = useId()
const windowsTabId = useId()
const macosTabId = useId()
const linuxTabId = useId()
const installPanelId = useId()

type InstallPlatform = 'windows' | 'macos' | 'linux'

const INSTALL_COMMANDS: Record<InstallPlatform, string> = {
  windows: 'irm https://raw.githubusercontent.com/jeffcj/meshstead/main/scripts/install-node.ps1 | iex',
  macos: 'curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead/main/scripts/install-node.sh | sh',
  linux: 'curl -fsSL https://raw.githubusercontent.com/jeffcj/meshstead/main/scripts/install-node.sh | sh',
}

const CUA_INSTALL_COMMANDS: Record<InstallPlatform, string> = {
  windows: 'irm https://cua.ai/driver/install.ps1 | iex',
  macos: 'curl -fsSL https://cua.ai/driver/install.sh | sh',
  linux: 'curl -fsSL https://cua.ai/driver/install.sh | sh',
}

const GITHUB_RELEASES_URL = 'https://github.com/jeffcj/meshstead/releases'

function detectDefaultPlatform(): InstallPlatform {
  if (typeof navigator !== 'undefined') {
    if (/windows/i.test(navigator.userAgent)) return 'windows'
    if (/macintosh|mac os x/i.test(navigator.userAgent)) return 'macos'
  }
  return 'linux'
}

const installPlatform = shallowRef<InstallPlatform>(detectDefaultPlatform())
const installTabButtons = useTemplateRef<HTMLButtonElement[]>('installTabButtons')

const installTabs = computed(() => [
  { id: 'windows' as const, label: 'Windows', domId: windowsTabId },
  { id: 'macos' as const, label: 'macOS', domId: macosTabId },
  { id: 'linux' as const, label: 'Linux / CLI', domId: linuxTabId },
])

function onInstallTabKeydown(event: KeyboardEvent, index: number) {
  const tabs = installTabs.value
  let nextIndex: number
  switch (event.key) {
    case 'ArrowRight':
      nextIndex = (index + 1) % tabs.length
      break
    case 'ArrowLeft':
      nextIndex = (index - 1 + tabs.length) % tabs.length
      break
    case 'Home':
      nextIndex = 0
      break
    case 'End':
      nextIndex = tabs.length - 1
      break
    default:
      return
  }
  const nextTab = tabs[nextIndex]
  if (!nextTab) return
  event.preventDefault()
  installPlatform.value = nextTab.id
  installTabButtons.value?.find((el) => el.dataset.installTab === nextTab.id)?.focus()
}

const activeTabId = computed(() => {
  if (installPlatform.value === 'windows') return windowsTabId
  if (installPlatform.value === 'macos') return macosTabId
  return linuxTabId
})
const desktopDownloadLabel = computed(() =>
  installPlatform.value === 'windows' ? 'View Windows installer on GitHub' : 'View macOS installer on GitHub',
)
const installCommand = computed(() => INSTALL_COMMANDS[installPlatform.value])
const cuaInstallCommand = computed(() => CUA_INSTALL_COMMANDS[installPlatform.value])
const cuaSetupCommands = computed(() => `${cuaInstallCommand.value}\nmeshstead-node cua doctor\nmeshstead-node policy set-cua lease`)
const { copy: copyInstallText, copied: installCopied } = useClipboard({ copiedDuring: 2000, legacy: true })
const { copy: copyCuaText, copied: cuaCopied } = useClipboard({ copiedDuring: 2000, legacy: true })
const { copy: copyPairCodeText, copied: pairCodeCopied } = useClipboard({ copiedDuring: 2000, legacy: true })

const { timestamp: nowMs, pause: pausePairClock, resume: resumePairClock } = useTimestamp({
  controls: true,
  scheduler: (cb) => useIntervalFn(cb, 1000),
})

watch(
  activePairCode,
  (code) => {
    if (code) {
      nowMs.value = Date.now()
      resumePairClock()
    } else {
      pausePairClock()
    }
  },
  { immediate: true },
)

const pairCodeExpiryLabel = computed(() => {
  const code = activePairCode.value
  if (!code) return ''
  const remainingSec = Math.ceil((new Date(code.expiresAt).getTime() - nowMs.value) / 1000)
  if (!Number.isFinite(remainingSec)) return `Expires ${formatDateTime(code.expiresAt)}`
  if (remainingSec <= 0) return 'Expired'
  const mins = Math.floor(remainingSec / 60)
  const secs = remainingSec % 60
  return `Expires in ${mins}:${String(secs).padStart(2, '0')}`
})

async function copyInstallCommand() {
  try {
    await copyInstallText(installCommand.value)
    toast.success('Copied install command to clipboard.')
  } catch {
    toast.error('Could not copy install command to clipboard.')
  }
}

async function copyCuaCommands() {
  try {
    await copyCuaText(cuaSetupCommands.value)
    toast.success('Copied CUA commands to clipboard.')
  } catch {
    toast.error('Could not copy CUA commands to clipboard.')
  }
}

async function copyPairCode() {
  if (!activePairCode.value) return
  try {
    await copyPairCodeText(activePairCode.value.code)
    toast.success('Copied pairing code to clipboard.')
  } catch {
    toast.error('Could not copy pairing code to clipboard.')
  }
}

function formatDateTime(iso: string | null) {
  if (!iso) return 'Never'
  return new Date(iso).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: 'numeric',
    minute: '2-digit',
  })
}

function statusLabel(d: UserDeviceView): string {
  if (d.paused && (d.online || d.inGraceWindow)) return 'Paused'
  if (d.online) return 'Online'
  if (d.inGraceWindow) return 'Reconnecting'
  return 'Offline'
}

function postureSummary(d: UserDeviceView): string {
  const files = d.filesPosture === 'AllowInRoots'
    ? `Files: Allow in roots (${d.allowedRootCount === 1 ? '1 allowed root' : `${d.allowedRootCount} allowed roots`})`
    : d.filesPosture === 'Ask'
      ? 'Files: Ask locally'
      : 'Files: Off'
  const shell = d.shellPosture === 'Allow'
    ? 'Shell: Allow'
    : d.shellPosture === 'Ask'
      ? 'Shell: Ask locally'
      : 'Shell: Off'
  const parts = [files, shell]
  if (d.screenPosture === 'Allow') {
    parts.push('Screen: Allow')
  } else if (d.screenPosture === 'Ask') {
    parts.push('Screen: Ask locally')
  }
  if (d.cuaPosture && d.cuaPosture !== 'Off') {
    parts.push(`CUA: ${d.cuaPosture}`)
  }
  return parts.join(' · ')
}
</script>

<template>
  <AdminPage
    title="Devices"
    description="Pair your own laptop or workstation with meshstead-node for local files, shell, screenshots, or optional desktop control inside your private 1-on-1 chats."
  >
    <p
      v-if="loadError"
      data-error
      role="alert"
      class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
    >
      {{ loadError }}
    </p>

    <div
      v-if="!query.isPending.value && !allowPersonalDevices"
      data-org-disabled-banner
      role="status"
      class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm text-notice-foreground"
    >
      <ShieldAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <p>
        Personal companion devices are currently disabled by your organization administrator. Existing connections are paused and new pairings are blocked until re-enabled.
      </p>
    </div>

    <Card data-install-node-card>
      <CardHeader>
        <CardTitle>
          1. Install <code class="font-mono text-base font-semibold">meshstead-node</code>
        </CardTitle>
        <CardDescription>
          Install the standalone companion binary on your laptop or workstation, then pair and run it below.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div
          role="tablist"
          aria-label="Operating system"
          class="inline-flex flex-wrap rounded-xl border bg-muted/40 p-1"
        >
          <button
            v-for="(tab, index) in installTabs"
            :id="tab.domId"
            :key="tab.id"
            ref="installTabButtons"
            type="button"
            role="tab"
            :data-install-tab="tab.id"
            :aria-selected="installPlatform === tab.id"
            :aria-controls="installPanelId"
            :tabindex="installPlatform === tab.id ? 0 : -1"
            :class="[
              'rounded-lg px-3 py-1.5 text-xs font-medium transition-colors focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11',
              installPlatform === tab.id
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
            ]"
            @click="installPlatform = tab.id"
            @keydown="onInstallTabKeydown($event, index)"
          >
            {{ tab.label }}
          </button>
        </div>

        <div
          :id="installPanelId"
          role="tabpanel"
          :aria-labelledby="activeTabId"
          class="space-y-3"
        >
          <template v-if="installPlatform === 'windows' || installPlatform === 'macos'">
            <div class="flex flex-col gap-2.5 sm:flex-row sm:items-center sm:justify-between rounded-xl border bg-muted/30 p-3.5">
              <div class="space-y-1">
                <p class="text-sm font-medium text-foreground">
                  {{ installPlatform === 'windows' ? 'Meshstead Node for Windows (x64 & ARM64)' : 'Meshstead Node for macOS (Apple Silicon)' }}
                </p>
                <p class="text-xs text-muted-foreground">
                  {{ installPlatform === 'windows'
                    ? 'Per-user desktop tray installer (no admin prompt required). Pair with one click, manage folders visually, and approve actions in-app.'
                    : 'Menu bar app with one-click pairing, visual folder permissions, and native approval cards.' }}
                </p>
              </div>
              <Button
                as="a"
                :href="GITHUB_RELEASES_URL"
                target="_blank"
                rel="noopener noreferrer"
                data-desktop-download-link
                class="shrink-0 pointer-coarse:min-h-11"
              >
                <ExternalLink data-icon="inline-start" />
                {{ desktopDownloadLabel }}
              </Button>
            </div>

            <details
              data-cli-install-details
              class="group rounded-xl border bg-muted/20 px-3.5 py-2 text-xs text-muted-foreground"
            >
              <summary
                class="flex cursor-pointer list-none items-center gap-1.5 font-medium text-foreground select-none focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden"
              >
                <ChevronRight class="size-3.5 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
                Prefer the standalone CLI?
              </summary>
              <div class="mt-2.5 space-y-2 border-t border-border/60 pt-2.5">
                <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
                  <pre
                    data-install-command
                    class="flex-1 overflow-x-auto rounded-xl border bg-card px-3 py-2.5 font-mono text-xs leading-relaxed text-foreground"
                  ><code>{{ installCommand }}</code></pre>
                  <Button
                    type="button"
                    variant="outline"
                    data-copy-install-command
                    class="shrink-0 pointer-coarse:min-h-11"
                    @click="copyInstallCommand"
                  >
                    <Check v-if="installCopied" data-icon="inline-start" />
                    <Copy v-else data-icon="inline-start" />
                    {{ installCopied ? 'Copied' : 'Copy command' }}
                  </Button>
                </div>
                <p>
                  Standalone archives and <code class="font-mono">SHA256SUMS.txt</code> are also on
                  <a
                    :href="GITHUB_RELEASES_URL"
                    target="_blank"
                    rel="noopener noreferrer"
                    data-github-releases-link
                    class="inline-flex items-center gap-1 font-medium text-foreground underline underline-offset-4 hover:text-primary focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:py-1"
                  >
                    GitHub Releases
                    <ExternalLink class="size-3" aria-hidden="true" />
                  </a>.
                </p>
              </div>
            </details>
          </template>

          <template v-else>
            <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
              <pre
                data-install-command
                class="flex-1 overflow-x-auto rounded-xl border bg-muted/40 px-3 py-2.5 font-mono text-xs leading-relaxed text-foreground"
              ><code>{{ installCommand }}</code></pre>
              <Button
                type="button"
                variant="outline"
                data-copy-install-command
                class="shrink-0 pointer-coarse:min-h-11"
                @click="copyInstallCommand"
              >
                <Check v-if="installCopied" data-icon="inline-start" />
                <Copy v-else data-icon="inline-start" />
                {{ installCopied ? 'Copied' : 'Copy command' }}
              </Button>
            </div>

            <p class="text-xs text-muted-foreground">
              Supports <code class="font-mono">linux-x64</code>, <code class="font-mono">linux-arm64</code>, and
              <code class="font-mono">systemd --user</code>. Download tarballs and verify
              <code class="font-mono">SHA256SUMS.txt</code> on
              <a
                :href="GITHUB_RELEASES_URL"
                target="_blank"
                rel="noopener noreferrer"
                data-github-releases-link
                class="inline-flex items-center gap-1 font-medium text-foreground underline underline-offset-4 hover:text-primary focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:py-1"
              >
                GitHub Releases
                <ExternalLink class="size-3" aria-hidden="true" />
              </a>.
            </p>
          </template>
        </div>

        <details
          data-cua-install-details
          class="group rounded-xl border bg-muted/30 px-3.5 py-2.5 text-xs text-muted-foreground"
        >
          <summary
            class="flex cursor-pointer list-none items-center gap-1.5 font-medium text-foreground select-none focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden"
          >
            <ChevronRight class="size-3.5 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
            Optional desktop control (CUA)
          </summary>
          <div class="mt-2.5 space-y-2 border-t border-border/60 pt-2.5">
            <p>
              Desktop control is off by default. To enable it locally, install
              <code class="font-mono">cua-driver</code>
              (<code class="font-mono">https://cua.ai/driver/install.sh</code> on macOS/Linux or
              <code class="font-mono">https://cua.ai/driver/install.ps1</code> on Windows), verify setup, and opt into a local lease:
            </p>
            <div class="flex flex-col gap-2 sm:flex-row sm:items-start">
              <pre
                data-cua-setup-commands
                class="flex-1 overflow-x-auto rounded-lg border bg-card px-3 py-2 font-mono text-xs leading-relaxed text-foreground"
              ><code>{{ cuaSetupCommands }}</code></pre>
              <Button
                type="button"
                variant="outline"
                size="sm"
                data-copy-cua-commands
                class="shrink-0 pointer-coarse:min-h-11"
                @click="copyCuaCommands"
              >
                <Check v-if="cuaCopied" data-icon="inline-start" />
                <Copy v-else data-icon="inline-start" />
                {{ cuaCopied ? 'Copied' : 'Copy commands' }}
              </Button>
            </div>
          </div>
        </details>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>2. Pair a device</CardTitle>
        <CardDescription>
          Generate a single-use 5-minute command and run it on your computer. Your device enforces its own local
          <code class="font-mono text-xs">policy.json</code> and only responds inside your private 1-on-1 chats.
        </CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <form class="flex flex-col gap-3 sm:flex-row sm:items-end" @submit.prevent="generatePairCode.mutate()">
          <div class="flex-1 space-y-1.5">
            <Label :for="deviceNameInputId">Device name (optional)</Label>
            <Input
              :id="deviceNameInputId"
              v-model="suggestedName"
              placeholder="e.g. Work Laptop"
              maxlength="80"
              :disabled="!allowPersonalDevices || generatePairCode.isPending.value"
            />
          </div>
          <Button
            type="submit"
            data-generate-pair-code
            class="pointer-coarse:min-h-11 sm:self-end"
            :disabled="!allowPersonalDevices || generatePairCode.isPending.value"
          >
            <Plus data-icon="inline-start" />
            {{ generatePairCode.isPending.value ? 'Generating…' : 'Generate pairing command' }}
          </Button>
        </form>

        <p
          v-if="pairError"
          data-pair-error
          role="alert"
          class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive"
        >
          {{ pairError }}
        </p>

        <div
          v-if="activePairCode"
          data-pair-code-panel
          class="space-y-3 rounded-2xl border bg-muted/40 p-4"
        >
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex flex-wrap items-center gap-2">
              <span class="text-sm font-semibold">Pairing code</span>
              <Badge variant="outline" class="font-mono text-xs">{{ activePairCode.code }}</Badge>
              <Button
                type="button"
                variant="outline"
                size="sm"
                data-copy-pair-code
                class="min-h-8 pointer-coarse:min-h-11"
                @click="copyPairCode"
              >
                <Check v-if="pairCodeCopied" class="size-3.5" aria-hidden="true" />
                <Copy v-else class="size-3.5" aria-hidden="true" />
                <span>{{ pairCodeCopied ? 'Copied' : 'Copy code' }}</span>
              </Button>
            </div>
            <span data-pair-code-countdown class="text-xs text-muted-foreground tabular-nums">
              {{ pairCodeExpiryLabel }}
            </span>
          </div>

          <div v-if="pairDeepLink" class="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between rounded-xl border bg-card p-3">
            <div class="space-y-0.5">
              <p class="text-xs font-medium text-foreground">Using the Meshstead Node desktop app?</p>
              <p class="text-xs text-muted-foreground">Hand off this 5-minute code directly to your tray app.</p>
            </div>
            <Button
              as="a"
              :href="pairDeepLink"
              data-open-pair-deeplink
              class="shrink-0 pointer-coarse:min-h-11"
            >
              <ExternalLink data-icon="inline-start" />
              Open in Meshstead Node
            </Button>
          </div>

          <div class="flex flex-col gap-2 sm:flex-row sm:items-center">
            <pre
              data-pair-command
              class="flex-1 overflow-x-auto rounded-xl border bg-card px-3 py-2.5 font-mono text-xs leading-relaxed text-foreground"
            ><code>{{ activePairCode.command }}</code></pre>
            <Button
              type="button"
              variant="outline"
              data-copy-pair-command
              class="shrink-0 pointer-coarse:min-h-11"
              @click="copyCommand"
            >
              <Check v-if="copied" data-icon="inline-start" />
              <Copy v-else data-icon="inline-start" />
              {{ copied ? 'Copied' : 'Copy command' }}
            </Button>
          </div>

          <p class="text-xs text-muted-foreground">
            Then run <code class="font-mono">meshstead-node run</code> to bring the device online. Configure allowed directories locally with
            <code class="font-mono">meshstead-node policy</code>.
          </p>
        </div>
      </CardContent>
    </Card>

    <Card>
      <CardHeader class="flex flex-row items-center justify-between gap-2">
        <div class="space-y-1">
          <CardTitle>Paired devices</CardTitle>
          <CardDescription>
            Live status and coarse local policy posture reported by each connected <code class="font-mono text-xs">meshstead-node</code>.
          </CardDescription>
        </div>
        <Button
          type="button"
          variant="outline"
          size="sm"
          class="shrink-0 pointer-coarse:min-h-11"
          :disabled="query.isFetching.value"
          @click="query.refetch()"
        >
          <RefreshCw :class="['size-4', query.isFetching.value && 'animate-spin']" aria-hidden="true" />
          <span class="sr-only sm:not-sr-only">Refresh</span>
        </Button>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="space-y-3" aria-busy="true" aria-label="Loading paired devices">
          <Skeleton class="h-20 w-full rounded-xl" />
          <Skeleton class="h-20 w-full rounded-xl" />
        </div>

        <Empty v-else-if="devices.length === 0" data-devices-empty>
          <EmptyHeader>
            <EmptyMedia variant="icon">
              <Laptop />
            </EmptyMedia>
            <EmptyTitle>No paired devices yet</EmptyTitle>
            <EmptyDescription>
              Generate a pairing command above to connect your laptop or workstation. Until a device is online, device tools stay hidden from your agents.
            </EmptyDescription>
          </EmptyHeader>
        </Empty>

        <ul v-else data-devices-list class="divide-y rounded-xl border bg-card">
          <li
            v-for="device in devices"
            :key="device.id"
            :data-device-id="device.id"
            class="flex flex-col gap-3 p-4 sm:flex-row sm:items-center sm:justify-between"
          >
            <div class="min-w-0 space-y-1.5">
              <div class="flex flex-wrap items-center gap-2">
                <span
                  aria-hidden="true"
                  :class="[
                    'inline-block size-2.5 shrink-0 rounded-full',
                    device.paused && (device.online || device.inGraceWindow)
                      ? 'bg-status-warning'
                      : device.online
                        ? 'bg-status-success'
                        : device.inGraceWindow
                          ? 'bg-status-warning'
                          : 'bg-muted-foreground/40',
                  ]"
                />
                <span class="font-semibold text-foreground break-words">{{ device.name }}</span>
                <Badge
                  variant="outline"
                  :class="
                    device.paused && (device.online || device.inGraceWindow)
                      ? 'border-status-warning/40 text-status-warning'
                      : device.online
                        ? 'border-status-success/40 text-status-success'
                        : 'text-muted-foreground'
                  "
                >
                  {{ statusLabel(device) }}
                </Badge>
                <Badge variant="secondary" class="font-mono text-xs">{{ device.slug }}</Badge>
              </div>

              <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
                <span data-device-posture>{{ postureSummary(device) }}</span>
                <span v-if="device.os">{{ device.os }}<template v-if="device.arch"> ({{ device.arch }})</template></span>
                <span class="font-mono">{{ device.tokenPrefix }}…</span>
                <span>Last seen {{ formatDateTime(device.lastSeenAt) }}</span>
              </div>

              <div v-if="device.mcpServers?.length" data-device-mcp-servers class="flex flex-wrap items-center gap-1.5 pt-0.5">
                <Badge
                  v-for="app in device.mcpServers"
                  :key="app.slug"
                  variant="outline"
                  :data-device-mcp-app="app.slug"
                  :class="
                    !app.healthy
                      ? 'border-destructive/40 text-destructive'
                      : app.posture === 'Off'
                        ? 'text-muted-foreground'
                        : 'border-status-success/40 text-status-success'
                  "
                >
                  {{ app.name }} · {{ app.posture }} ({{ app.toolCount }})
                </Badge>
              </div>
            </div>

            <div class="flex flex-wrap items-center gap-2 sm:shrink-0">
              <Button
                v-if="device.online || device.inGraceWindow"
                type="button"
                :variant="device.paused ? 'default' : 'outline'"
                size="sm"
                data-toggle-pause-device
                class="pointer-coarse:min-h-11"
                :disabled="togglePause.isPending.value"
                @click="togglePause.mutate({ id: device.id, paused: !device.paused })"
              >
                <Play v-if="device.paused" data-icon="inline-start" />
                <Pause v-else data-icon="inline-start" />
                {{ device.paused ? 'Resume' : 'Pause' }}
              </Button>
              <Button
                type="button"
                variant="outline"
                size="sm"
                data-rename-device
                class="pointer-coarse:min-h-11"
                @click="startRename(device)"
              >
                <Pencil data-icon="inline-start" />
                Rename
              </Button>
              <Button
                type="button"
                variant="destructive"
                size="sm"
                data-revoke-device
                class="pointer-coarse:min-h-11"
                @click="confirmingRevoke = device"
              >
                <Trash2 data-icon="inline-start" />
                Revoke
              </Button>
            </div>
          </li>
        </ul>
      </CardContent>
    </Card>

    <Dialog :open="editingDevice !== null" @update:open="(open) => { if (!open) editingDevice = null }">
      <DialogContent class="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Rename device</DialogTitle>
          <DialogDescription>
            Choose a clear name so you can identify this computer in Settings and when targeting multiple devices.
          </DialogDescription>
        </DialogHeader>
        <form class="space-y-4" @submit.prevent="submitRename">
          <div class="space-y-1.5">
            <Label :for="renameInputId">Device name</Label>
            <Input :id="renameInputId" v-model="renameDraft" maxlength="80" required />
            <p v-if="renameError" role="alert" class="text-sm font-medium text-destructive">{{ renameError }}</p>
          </div>
          <DialogFooter>
            <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="editingDevice = null">
              Cancel
            </Button>
            <Button type="submit" data-confirm-rename class="pointer-coarse:min-h-11" :disabled="saveRename.isPending.value">
              {{ saveRename.isPending.value ? 'Saving…' : 'Save name' }}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>

    <ConfirmDialog
      :open="confirmingRevoke !== null"
      :title="`Revoke ${confirmingRevoke?.name ?? 'device'}?`"
      description="This immediately disconnects the device and invalidates its token. You can pair it again later with a new code."
      confirm-label="Revoke device"
      confirming-label="Revoking…"
      confirm-test-id="confirm-revoke-device"
      :busy="confirmRevoke.isPending.value"
      @update:open="(open) => { if (!open) confirmingRevoke = null }"
      @confirm="confirmingRevoke && confirmRevoke.mutate(confirmingRevoke.id)"
    />
  </AdminPage>
</template>
