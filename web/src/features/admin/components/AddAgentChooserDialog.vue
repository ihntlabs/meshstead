<script setup lang="ts">
import { ArrowLeft, Bot, Check, ChevronRight, Copy, Globe, Laptop, Server, Terminal } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'

const emit = defineEmits<{
  selectNative: []
  selectA2a: []
}>()

const open = defineModel<boolean>('open', { default: false })

const step = shallowRef<'choose' | 'bridged-cli'>('choose')
const presets = [
  { id: 'claude-code', label: 'Claude Code' },
  { id: 'hermes', label: 'Hermes' },
  { id: 'codex', label: 'Codex' },
  { id: 'gemini-cli', label: 'Gemini CLI' },
  { id: 'opencode', label: 'OpenCode' },
  { id: 'copilot', label: 'Copilot' },
] as const
const selectedPreset = shallowRef<string>('claude-code')
const command = computed(() => `meshstead-node agent add ${selectedPreset.value}`)
const { copy, copied } = useClipboard({ source: command, legacy: true })

watch(open, (v) => {
  if (v) step.value = 'choose'
})

function chooseNative() {
  open.value = false
  emit('selectNative')
}

function chooseA2a() {
  open.value = false
  emit('selectA2a')
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg">
      <template v-if="step === 'choose'">
        <DialogHeader>
          <DialogTitle>Add an agent</DialogTitle>
          <DialogDescription>Choose which runtime powers this agent.</DialogDescription>
        </DialogHeader>

        <div class="space-y-2.5 pt-1">
          <button
            type="button"
            data-choose-agent-native
            class="flex w-full items-center gap-3.5 rounded-xl border border-border bg-card p-3.5 text-left transition-colors hover:border-primary/40 hover:bg-muted/40 focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-14"
            @click="chooseNative"
          >
            <span class="grid size-10 shrink-0 place-items-center rounded-xl bg-primary/10 text-primary" aria-hidden="true">
              <Bot class="size-5" />
            </span>
            <div class="min-w-0 flex-1 space-y-0.5">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-sm font-semibold text-foreground">Native agent</span>
                <Badge variant="secondary" class="text-[0.6875rem]">Recommended</Badge>
              </div>
              <p class="text-xs leading-relaxed text-muted-foreground">
                Runs inside Meshstead using your configured LLM providers, tools, memory, and sandbox or workspace.
              </p>
            </div>
            <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          </button>

          <button
            type="button"
            data-choose-agent-bridged
            class="flex w-full items-center gap-3.5 rounded-xl border border-border bg-card p-3.5 text-left transition-colors hover:border-primary/40 hover:bg-muted/40 focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-14"
            @click="step = 'bridged-cli'"
          >
            <span class="grid size-10 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
              <Terminal class="size-5" />
            </span>
            <div class="min-w-0 flex-1 space-y-0.5">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-sm font-semibold text-foreground">Bridged CLI agent</span>
                <Badge variant="outline" class="text-[0.6875rem]">ACP</Badge>
              </div>
              <p class="text-xs leading-relaxed text-muted-foreground">
                Connect Claude Code, Hermes, Codex, Gemini CLI, OpenCode, or Copilot running on your laptop/WSL or a shared Workspace Host.
              </p>
            </div>
            <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          </button>

          <button
            type="button"
            data-choose-agent-a2a
            class="flex w-full items-center gap-3.5 rounded-xl border border-border bg-card p-3.5 text-left transition-colors hover:border-primary/40 hover:bg-muted/40 focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-14"
            @click="chooseA2a"
          >
            <span class="grid size-10 shrink-0 place-items-center rounded-xl bg-secondary text-secondary-foreground" aria-hidden="true">
              <Globe class="size-5" />
            </span>
            <div class="min-w-0 flex-1 space-y-0.5">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-sm font-semibold text-foreground">Remote A2A peer</span>
                <Badge variant="outline" class="text-[0.6875rem]">HTTP A2A v1.0</Badge>
              </div>
              <p class="text-xs leading-relaxed text-muted-foreground">
                Connect an always-on external agent server (such as a remote Hermes gateway). Prompt-only — zero Meshstead tools or vault secrets.
              </p>
            </div>
            <ChevronRight class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
          </button>
        </div>
      </template>

      <template v-else>
        <DialogHeader>
          <DialogTitle>Connect a Bridged CLI agent (ACP)</DialogTitle>
          <DialogDescription>
            Agents added via <code class="font-mono text-xs">meshstead-node</code> appear automatically as soon as the host connects.
          </DialogDescription>
        </DialogHeader>

        <div class="space-y-4">
          <div class="space-y-2">
            <p class="text-xs font-medium text-muted-foreground">1. Pick a CLI preset and run on your host:</p>
            <div class="flex flex-wrap gap-1.5">
              <Button
                v-for="p in presets"
                :key="p.id"
                type="button"
                size="sm"
                :data-cli-preset="p.id"
                :variant="selectedPreset === p.id ? 'default' : 'outline'"
                class="pointer-coarse:min-h-11"
                @click="selectedPreset = p.id"
              >
                {{ p.label }}
              </Button>
            </div>
            <div class="flex items-center gap-2 rounded-lg border border-border bg-muted px-3 py-2">
              <code data-bridged-cli-command class="min-w-0 flex-1 overflow-x-auto font-mono text-xs text-foreground">{{ command }}</code>
              <Button
                type="button"
                size="icon"
                variant="ghost"
                class="size-8 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
                aria-label="Copy agent add command"
                @click="copy(command)"
              >
                <Check v-if="copied" class="size-4 text-status-success" aria-hidden="true" />
                <Copy v-else class="size-4" aria-hidden="true" />
              </Button>
            </div>
          </div>

          <div class="space-y-2">
            <p class="text-xs font-medium text-muted-foreground">2. Ensure your host is paired:</p>
            <div class="grid gap-2 sm:grid-cols-2">
              <RouterLink
                to="/settings/devices"
                data-bridged-link-devices
                class="flex items-start gap-2.5 rounded-xl border border-border bg-card p-3 transition-colors hover:border-primary/40 hover:bg-muted/40 pointer-coarse:min-h-11"
                @click="open = false"
              >
                <Laptop class="mt-0.5 size-4 shrink-0 text-primary" aria-hidden="true" />
                <span class="min-w-0 space-y-0.5">
                  <span class="block text-xs font-semibold text-foreground">Personal 1-on-1</span>
                  <span class="block text-xs text-muted-foreground">Your laptop or WSL in Devices</span>
                </span>
              </RouterLink>
              <RouterLink
                to="/admin/infrastructure?tab=hosts"
                data-bridged-link-hosts
                class="flex items-start gap-2.5 rounded-xl border border-border bg-card p-3 transition-colors hover:border-primary/40 hover:bg-muted/40 pointer-coarse:min-h-11"
                @click="open = false"
              >
                <Server class="mt-0.5 size-4 shrink-0 text-primary" aria-hidden="true" />
                <span class="min-w-0 space-y-0.5">
                  <span class="block text-xs font-semibold text-foreground">Shared team rooms</span>
                  <span class="block text-xs text-muted-foreground">Org Workspace Host in Hosts &amp; bridges</span>
                </span>
              </RouterLink>
            </div>
          </div>
        </div>

        <DialogFooter class="flex-row justify-between sm:justify-between">
          <Button type="button" variant="ghost" class="pointer-coarse:min-h-11" @click="step = 'choose'">
            <ArrowLeft class="size-3.5" aria-hidden="true" />
            Back
          </Button>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">Done</Button>
        </DialogFooter>
      </template>
    </DialogContent>
  </Dialog>
</template>
