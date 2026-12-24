<script setup lang="ts">
import { Check, Copy, Terminal } from '@lucide/vue'
import { computed, onWatcherCleanup, shallowRef, useId, watch } from 'vue'

type CommandMode = 'pull' | 'build'

const props = withDefaults(
  defineProps<{
    compact?: boolean
    showModeToggle?: boolean
  }>(),
  {
    compact: false,
    showModeToggle: true,
  },
)

const mode = shallowRef<CommandMode>('pull')
const copied = shallowRef(false)
const copyError = shallowRef(false)
const commandId = useId()

const commands: Record<CommandMode, string> = {
  pull: 'docker compose -f deploy/compose.quickstart.yaml up -d',
  build: 'docker compose -f deploy/compose.quickstart.yaml up -d --build',
}

const activeCommand = computed(() => commands[mode.value])

watch(copied, (isCopied) => {
  if (!isCopied) return
  const timer = window.setTimeout(() => {
    copied.value = false
  }, 2200)
  onWatcherCleanup(() => window.clearTimeout(timer))
})

watch(copyError, (hasError) => {
  if (!hasError) return
  const timer = window.setTimeout(() => {
    copyError.value = false
  }, 2600)
  onWatcherCleanup(() => window.clearTimeout(timer))
})

function execCommandCopy(text: string): boolean {
  const textarea = document.createElement('textarea')
  textarea.value = text
  textarea.setAttribute('readonly', '')
  textarea.style.position = 'fixed'
  textarea.style.opacity = '0'
  document.body.appendChild(textarea)
  textarea.select()
  try {
    return document.execCommand('copy')
  } finally {
    document.body.removeChild(textarea)
  }
}

async function copyCommand() {
  const text = activeCommand.value
  try {
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText(text)
        copyError.value = false
        copied.value = true
        return
      } catch {
        // Fall through to execCommand when Clipboard API permission is denied (e.g. headless / HTTP).
      }
    }
    if (!execCommandCopy(text)) throw new Error('Copy command failed')
    copyError.value = false
    copied.value = true
  } catch {
    copied.value = false
    copyError.value = true
  }
}
</script>

<template>
  <div class="ms-copy-bar" :class="{ 'is-compact': props.compact }">
    <div v-if="props.showModeToggle" class="ms-copy-modes" role="group" aria-label="Compose start mode">
      <button
        type="button"
        class="ms-copy-mode"
        :class="{ 'is-active': mode === 'pull' }"
        :aria-pressed="mode === 'pull'"
        @click="mode = 'pull'"
      >
        Prebuilt image
      </button>
      <button
        type="button"
        class="ms-copy-mode"
        :class="{ 'is-active': mode === 'build' }"
        :aria-pressed="mode === 'build'"
        @click="mode = 'build'"
      >
        Build from source
      </button>
    </div>

    <div class="ms-copy-surface">
      <span class="ms-copy-prompt" aria-hidden="true">
        <Terminal :size="16" />
      </span>
      <code :id="commandId" class="ms-copy-code">{{ activeCommand }}</code>
      <button
        type="button"
        class="ms-copy-btn"
        :aria-describedby="commandId"
        :aria-label="copied ? 'Command copied' : 'Copy quickstart command'"
        @click="copyCommand"
      >
        <Check v-if="copied" :size="16" />
        <Copy v-else :size="16" />
        <span>{{ copied ? 'Copied' : copyError ? 'Retry' : 'Copy' }}</span>
      </button>
    </div>

    <span class="ms-sr-only" aria-live="polite">
      {{ copied ? 'Copied Docker Compose command to clipboard.' : copyError ? 'Unable to copy automatically. Select the command text manually.' : '' }}
    </span>
  </div>
</template>

<style scoped>
.ms-copy-bar {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  width: 100%;
  max-width: 41rem;
}

.ms-copy-modes {
  display: inline-flex;
  align-self: flex-start;
  gap: 0.25rem;
  padding: 0.25rem;
  border: 1px solid var(--vp-c-divider);
  border-radius: 9999px;
  background: var(--vp-c-bg-alt);
}

.ms-copy-mode {
  min-height: 36px;
  padding: 0.25rem 0.85rem;
  border: 0;
  border-radius: 9999px;
  background: transparent;
  color: var(--vp-c-text-2);
  font-size: 0.8125rem;
  font-weight: 500;
  cursor: pointer;
  transition: background-color 140ms var(--ms-ease), color 140ms var(--ms-ease);
}

.ms-copy-mode:hover {
  color: var(--vp-c-text-1);
}

.ms-copy-mode.is-active {
  background: var(--vp-c-bg-elv);
  color: var(--vp-c-text-1);
  box-shadow: var(--ms-shadow-1);
}

.ms-copy-surface {
  display: flex;
  align-items: center;
  gap: 0.625rem;
  min-height: 52px;
  padding: 0.375rem 0.375rem 0.375rem 0.875rem;
  border: 1px solid var(--vp-c-divider);
  border-radius: 0.875rem;
  background: var(--vp-c-bg-elv);
  box-shadow: var(--ms-shadow-1);
}

.ms-copy-prompt {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  color: var(--vp-c-brand-1);
}

.ms-copy-code {
  flex: 1 1 auto;
  min-width: 0;
  overflow-x: auto;
  padding: 0.375rem 0;
  font-family: var(--vp-font-family-mono);
  font-size: 0.84rem;
  line-height: 1.4;
  color: var(--vp-c-text-1);
  white-space: nowrap;
  background: transparent;
}

.ms-copy-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 0.375rem;
  flex-shrink: 0;
  min-width: 82px;
  min-height: 44px;
  padding: 0 0.9rem;
  border: 1px solid var(--vp-c-divider);
  border-radius: 0.625rem;
  background: var(--vp-c-bg-alt);
  color: var(--vp-c-text-1);
  font-size: 0.8125rem;
  font-weight: 600;
  cursor: pointer;
  transition:
    background-color 140ms var(--ms-ease),
    border-color 140ms var(--ms-ease),
    color 140ms var(--ms-ease);
}

.ms-copy-btn:hover {
  border-color: var(--vp-c-brand-1);
  color: var(--vp-c-brand-1);
}

.ms-sr-only {
  position: absolute;
  width: 1px;
  height: 1px;
  padding: 0;
  margin: -1px;
  overflow: hidden;
  clip: rect(0, 0, 0, 0);
  white-space: nowrap;
  border: 0;
}

@media (pointer: coarse) {
  .ms-copy-mode {
    min-height: 44px;
  }
}

@media (max-width: 640px) {
  .ms-copy-bar {
    max-width: 100%;
  }

  .ms-copy-surface {
    padding-left: 0.75rem;
  }

  .ms-copy-code {
    font-size: 0.78rem;
  }
}
</style>
