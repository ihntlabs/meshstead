<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { LanBridgePairCodeCreatedView } from '@/features/admin/lanBridgesApi'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

const props = defineProps<{
  generating: boolean
  disabled: boolean
  onGenerate: (name: string | null) => Promise<LanBridgePairCodeCreatedView>
}>()

const open = defineModel<boolean>('open', { default: false })

type SetupMethod = 'docker' | 'ha-addon' | 'cli'
const setupMethod = shallowRef<SetupMethod>('docker')
const bridgeNameInput = shallowRef('')
const pairCodeResult = shallowRef<LanBridgePairCodeCreatedView | null>(null)
const copiedKey = shallowRef<string | null>(null)
const pairNameId = useId()
const { copy } = useClipboard({ legacy: true })

watch(open, (v) => {
  if (!v) {
    bridgeNameInput.value = ''
    pairCodeResult.value = null
    setupMethod.value = 'docker'
  }
})

const setupSnippet = computed(() => {
  if (!pairCodeResult.value) return ''
  switch (setupMethod.value) {
    case 'docker':
      return pairCodeResult.value.dockerComposeYaml
    case 'ha-addon':
      return pairCodeResult.value.haAddonConfigSnippet
    case 'cli':
      return pairCodeResult.value.cliCommand
    default:
      return ''
  }
})

async function generate() {
  pairCodeResult.value = await props.onGenerate(bridgeNameInput.value.trim() || null)
}

async function copyText(key: string, text: string) {
  await copy(text)
  copiedKey.value = key
  toast.success('Copied to clipboard.')
  setTimeout(() => {
    if (copiedKey.value === key) copiedKey.value = null
  }, 2000)
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-xl">
      <DialogHeader>
        <DialogTitle>Pair a LAN bridge</DialogTitle>
        <DialogDescription>
          Generate a 5-minute single-use pairing code and pick your deployment method (Home Assistant or local-network MCP).
        </DialogDescription>
      </DialogHeader>

      <div class="space-y-4">
        <div class="flex flex-col gap-3 sm:flex-row sm:items-end">
          <div class="min-w-0 flex-1 space-y-1.5">
            <Label :for="pairNameId">Bridge name (optional)</Label>
            <Input
              :id="pairNameId"
              v-model="bridgeNameInput"
              placeholder="e.g. Home Assistant Bridge"
              :disabled="disabled || generating"
            />
          </div>
          <Button
            type="button"
            data-generate-lan-bridge-code
            class="pointer-coarse:min-h-11"
            :disabled="disabled || generating"
            @click="generate"
          >
            {{ generating ? 'Generating…' : 'Generate pairing code' }}
          </Button>
        </div>

        <div v-if="pairCodeResult" class="space-y-3 rounded-xl border border-border bg-muted/40 p-3.5">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex items-center gap-2">
              <span class="text-xs font-medium tracking-wide text-muted-foreground uppercase">Pairing Code</span>
              <code class="rounded border border-border bg-background px-2 py-0.5 font-mono text-sm font-semibold text-foreground">
                {{ pairCodeResult.code }}
              </code>
            </div>
            <Button type="button" size="sm" variant="ghost" class="pointer-coarse:min-h-11" @click="copyText('code', pairCodeResult.code)">
              <Check v-if="copiedKey === 'code'" class="size-3.5 text-status-success" aria-hidden="true" />
              <Copy v-else class="size-3.5" aria-hidden="true" />
              Copy code
            </Button>
          </div>

          <div class="flex flex-wrap gap-1.5 border-b border-border pb-2" role="tablist" aria-label="Bridge setup method">
            <Button
              type="button"
              size="sm"
              :variant="setupMethod === 'docker' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'docker'"
              class="pointer-coarse:min-h-11"
              @click="setupMethod = 'docker'"
            >
              Docker Compose
            </Button>
            <Button
              type="button"
              size="sm"
              :variant="setupMethod === 'ha-addon' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'ha-addon'"
              class="pointer-coarse:min-h-11"
              @click="setupMethod = 'ha-addon'"
            >
              Home Assistant Add-on
            </Button>
            <Button
              type="button"
              size="sm"
              :variant="setupMethod === 'cli' ? 'default' : 'ghost'"
              role="tab"
              :aria-selected="setupMethod === 'cli'"
              class="pointer-coarse:min-h-11"
              @click="setupMethod = 'cli'"
            >
              Raspberry Pi / Linux CLI
            </Button>
          </div>

          <pre class="overflow-x-auto rounded-md border border-border bg-background p-3 font-mono text-xs text-foreground">{{ setupSnippet }}</pre>
          <Button type="button" size="sm" variant="secondary" class="pointer-coarse:min-h-11" @click="copyText('snippet', setupSnippet)">
            <Check v-if="copiedKey === 'snippet'" class="size-3.5 text-status-success" aria-hidden="true" />
            <Copy v-else class="size-3.5" aria-hidden="true" />
            Copy setup snippet
          </Button>
        </div>
      </div>

      <DialogFooter>
        <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">Done</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
