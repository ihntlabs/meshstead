<script setup lang="ts">
import { AlertTriangle, Check, Eye, EyeOff, Lock, ShieldCheck, SlidersHorizontal, X } from '@lucide/vue'
import { computed, onBeforeUnmount, ref, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { Alert } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import type { AdminConfigRequest, AdminConfigSubmitPayload } from '../types'

const props = defineProps<{
  configRequest: AdminConfigRequest
  agentName: string
  busy?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  submit: [payload: AdminConfigSubmitPayload]
  cancel: []
}>()

const uid = useId()
const urlId = `${uid}-url`
const apiKeyId = `${uid}-apikey`
const modelId = `${uid}-model`
const botTokenId = `${uid}-bottoken`
const appTokenId = `${uid}-apptoken`
const mcpSecretId = `${uid}-mcpsecret`
const switchAgentId = `${uid}-switch-agent`
const autoEnableId = `${uid}-auto-enable`

const endpointUrl = ref(props.configRequest.endpointUrl ?? '')
const apiKey = ref('')
const model = ref(props.configRequest.suggestedModel ?? '')
const switchAgent = ref(Boolean(props.configRequest.switchAgentId && props.configRequest.suggestedModel))
const botToken = ref('')
const appToken = ref('')
const mcpSecret = ref('')
const secretEnvValues = ref<Record<string, string>>({})
const autoEnableTools = ref(props.configRequest.mcpAutoEnableTools)
const showSecret = ref(false)
const localError = ref<string | null>(null)

function clearSecrets() {
  apiKey.value = ''
  botToken.value = ''
  appToken.value = ''
  mcpSecret.value = ''
  secretEnvValues.value = {}
  showSecret.value = false
  localError.value = null
}

watch(
  () => props.configRequest.endpointUrl,
  (next) => {
    if (props.configRequest.status === 'pending' && next && !endpointUrl.value) {
      endpointUrl.value = next
    }
  },
)

watch(
  () => props.configRequest.status,
  (status) => {
    if (status !== 'pending') clearSecrets()
  },
)

onBeforeUnmount(() => {
  clearSecrets()
})

const isCustomEndpoint = computed(() => {
  if (props.configRequest.isPinnedPreset) return false
  if (props.configRequest.target === 'channel') return false
  if (props.configRequest.target === 'mcp_server' && props.configRequest.mcpTransport === 'stdio') return false
  return true
})

const isChatGptPreset = computed(() =>
  props.configRequest.target === 'provider' && props.configRequest.presetId === 'chatgpt',
)

const effectiveHost = computed(() => {
  const raw = endpointUrl.value.trim() || props.configRequest.endpointUrl || ''
  if (!raw) return props.configRequest.endpointHost || ''
  try {
    const parsed = new URL(raw)
    return parsed.port ? `${parsed.hostname}:${parsed.port}` : parsed.hostname
  } catch {
    return props.configRequest.endpointHost || raw
  }
})

const needsUrlInput = computed(() => {
  if (props.configRequest.isPinnedPreset) return false
  if (props.configRequest.target === 'provider') return true
  if (props.configRequest.target === 'search' && props.configRequest.presetId === 'searxng') return true
  if (props.configRequest.target === 'voice' && props.configRequest.presetId === 'openai-custom') return true
  if (props.configRequest.target === 'image_gen' && props.configRequest.presetId === 'openai-custom') return true
  if (props.configRequest.target === 'mcp_server' && props.configRequest.mcpTransport !== 'stdio') return true
  return false
})

const needsApiKeyInput = computed(() => {
  const req = props.configRequest
  if (req.target === 'provider') return req.presetId !== 'chatgpt'
  if (req.target === 'search') return req.presetId === 'brave'
  if (req.target === 'voice') return req.presetId === 'elevenlabs' || req.presetId === 'openai-custom'
  if (req.target === 'image_gen') return req.presetId === 'openai' || req.presetId === 'gemini' || req.presetId === 'openai-custom'
  return false
})

const needsChannelTokens = computed(() => props.configRequest.target === 'channel')
const isSlackChannel = computed(() => props.configRequest.target === 'channel' && props.configRequest.channelId === 'slack')
const isStdioMcp = computed(() => props.configRequest.target === 'mcp_server' && props.configRequest.mcpTransport === 'stdio')
const needsHttpMcpSecret = computed(
  () =>
    props.configRequest.target === 'mcp_server'
    && props.configRequest.mcpTransport !== 'stdio'
    && (props.configRequest.mcpAuthKind === 'bearer' || props.configRequest.mcpAuthKind === 'header'),
)

const showSwitchAgent = computed(
  () => props.configRequest.target === 'provider' && Boolean(props.configRequest.switchAgentId || props.configRequest.agent),
)

const primaryButtonLabel = computed(() => {
  if (props.busy) return 'Saving…'
  if (props.configRequest.target === 'provider' && props.configRequest.presetId !== 'chatgpt') return 'Test & Save'
  return 'Save & Apply'
})

const trustNote = computed(
  () =>
    props.configRequest.description ||
    `Secrets entered here are encrypted directly on the server and never sent to ${props.agentName} or saved in chat transcripts.`,
)

const displayedError = computed(() => localError.value || props.error || null)

function onSecretEnvInput(key: string, val: string | number) {
  secretEnvValues.value = { ...secretEnvValues.value, [key]: String(val) }
}

function onSubmit() {
  localError.value = null
  const req = props.configRequest

  if (needsUrlInput.value && !endpointUrl.value.trim()) {
    localError.value = 'Enter an endpoint URL.'
    return
  }

  if (needsApiKeyInput.value && !req.allowKeyless && !apiKey.value.trim()) {
    localError.value = 'Enter an API key.'
    return
  }

  if (needsChannelTokens.value) {
    if (!botToken.value.trim()) {
      localError.value = 'Enter the bot token.'
      return
    }
    if (isSlackChannel.value && !appToken.value.trim()) {
      localError.value = 'Enter the Slack app-level token (xapp-…).'
      return
    }
    emit('submit', {
      botToken: botToken.value.trim(),
      ...(isSlackChannel.value ? { appToken: appToken.value.trim() } : {}),
    })
    return
  }

  if (req.target === 'mcp_server') {
    if (isStdioMcp.value) {
      for (const key of req.mcpSecretEnvKeys) {
        if (!secretEnvValues.value[key]?.trim()) {
          localError.value = `Enter a value for ${key}.`
          return
        }
      }
      emit('submit', {
        secretEnvValues: { ...secretEnvValues.value },
        autoEnableTools: autoEnableTools.value,
      })
      return
    }

    if (needsHttpMcpSecret.value && !mcpSecret.value.trim()) {
      localError.value = 'Enter the authentication token or secret.'
      return
    }

    emit('submit', {
      endpointUrl: endpointUrl.value.trim() || req.endpointUrl,
      ...(needsHttpMcpSecret.value ? { secret: mcpSecret.value.trim() } : {}),
      autoEnableTools: autoEnableTools.value,
    })
    return
  }

  emit('submit', {
    ...(needsUrlInput.value ? { endpointUrl: endpointUrl.value.trim() } : {}),
    ...(needsApiKeyInput.value && apiKey.value.trim() ? { apiKey: apiKey.value.trim() } : {}),
    ...(req.target === 'provider' ? { testConnection: req.presetId !== 'chatgpt' } : {}),
    ...(model.value.trim() ? { model: model.value.trim() } : {}),
    ...(showSwitchAgent.value ? { switchAgent: switchAgent.value } : {}),
  })
}
</script>

<template>
  <Alert
    data-admin-config-card
    :data-admin-config-target="configRequest.target"
    :data-admin-config-status="configRequest.status"
    class="admin-config-card flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5"
  >
    <div class="flex items-start gap-3">
      <span
        class="grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong"
        aria-hidden="true"
      >
        <Check v-if="configRequest.status === 'submitted'" class="size-5" />
        <SlidersHorizontal v-else class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="inline-flex items-center gap-1.5 text-xs font-medium text-notice-foreground/75">
            <Lock class="size-3.5" aria-hidden="true" />
            <span data-admin-config-eyebrow>Admin · Encrypted setup</span>
          </span>
          <div class="flex flex-wrap items-center gap-1.5">
            <Badge
              v-if="configRequest.isPinnedPreset && configRequest.presetId"
              data-admin-config-preset-badge
              variant="outline"
              class="border-status-success/30 bg-status-success/10 text-status-success"
            >
              <ShieldCheck class="mr-1 size-3" aria-hidden="true" />
              Verified preset
            </Badge>
            <Badge
              v-if="configRequest.status === 'submitted'"
              data-admin-config-badge="submitted"
              variant="outline"
              class="border-status-success/30 bg-status-success/15 text-status-success"
            >
              ✓ Saved
            </Badge>
            <Badge
              v-else-if="configRequest.status === 'cancelled'"
              data-admin-config-badge="cancelled"
              variant="outline"
              class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
            >
              Cancelled
            </Badge>
            <Badge
              v-else
              data-admin-config-badge="pending"
              variant="outline"
              class="border-notice-border bg-card/70 text-notice-foreground"
            >
              Pending
            </Badge>
          </div>
        </div>
        <p data-admin-config-title class="text-[1.0625rem] leading-snug font-semibold break-words">
          {{ configRequest.title }}
        </p>
        <p data-admin-config-description class="text-sm leading-relaxed break-words text-notice-foreground/85">
          {{ trustNote }}
        </p>
      </div>
    </div>

    <!-- Unmistakable custom-endpoint warning badge (anti-phishing) -->
    <div
      v-if="isCustomEndpoint && effectiveHost"
      data-admin-config-custom-warning
      class="flex items-start gap-2 rounded-xl border border-status-warning bg-status-warning/10 px-3 py-2 text-xs text-status-warning"
    >
      <AlertTriangle class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
      <div class="min-w-0 break-words">
        <span class="font-semibold">Custom endpoint: {{ effectiveHost }}</span>
        <span class="ml-1 text-notice-foreground/85">
          — verify this host before entering any API key or token.
        </span>
      </div>
    </div>

    <!-- Verified pinned preset origin chip -->
    <div
      v-else-if="configRequest.isPinnedPreset && configRequest.endpointUrl"
      data-admin-config-pinned-origin
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground"
    >
      <span class="font-medium text-muted-foreground">Endpoint:</span>
      <code class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all">
        {{ configRequest.endpointUrl }}
      </code>
    </div>

    <!-- ChatGPT account sign-in guidance -->
    <div
      v-if="isChatGptPreset"
      data-admin-config-chatgpt-notice
      class="rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs leading-relaxed text-card-foreground"
    >
      Sign in to your ChatGPT account in
      <RouterLink
        to="/admin/providers"
        data-admin-config-chatgpt-link
        class="font-medium text-notice-strong underline underline-offset-2 hover:text-notice-foreground"
      >
        Admin → Model Providers
      </RouterLink>
      first, then click <span class="font-medium">Save &amp; Apply</span>.
    </div>

    <!-- Stdio MCP command summary -->
    <div
      v-if="isStdioMcp && configRequest.mcpCommand"
      data-admin-config-stdio-summary
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground"
    >
      <span class="font-medium text-muted-foreground">Sandboxed command:</span>
      <code class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all">
        {{ configRequest.mcpCommand }} {{ configRequest.mcpArgs.join(' ') }}
      </code>
    </div>

    <form
      v-if="configRequest.status === 'pending' && configRequest.canSubmit"
      data-admin-config-form
      class="flex flex-col gap-3"
      @submit.prevent="onSubmit"
    >
      <div v-if="needsUrlInput" class="flex flex-col gap-1.5">
        <Label :for="urlId">Endpoint URL</Label>
        <Input
          :id="urlId"
          v-model="endpointUrl"
          data-admin-config-input="endpointUrl"
          type="url"
          autocomplete="off"
          placeholder="https://api.example.com/v1"
          :disabled="busy"
        />
      </div>

      <div v-if="needsApiKeyInput" class="flex flex-col gap-1.5">
        <Label :for="apiKeyId">
          API key
          <span v-if="configRequest.allowKeyless" class="font-normal text-muted-foreground">(optional for local)</span>
        </Label>
        <div class="relative flex items-center">
          <Input
            :id="apiKeyId"
            v-model="apiKey"
            data-admin-config-input="apiKey"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="off"
            :placeholder="configRequest.allowKeyless ? 'Leave blank for keyless local runtime' : 'Paste API key'"
            class="pr-11"
            :disabled="busy"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon"
            data-admin-config-toggle-visibility
            class="absolute right-1 size-9 text-muted-foreground"
            :aria-label="showSecret ? 'Hide secret' : 'Show secret'"
            :disabled="busy"
            @click="showSecret = !showSecret"
          >
            <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
            <Eye v-else class="size-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      <!-- Channel tokens -->
      <template v-if="needsChannelTokens">
        <div class="flex flex-col gap-1.5">
          <Label :for="botTokenId">
            {{ isSlackChannel ? 'Bot Token (xoxb-…)' : 'Bot Token' }}
          </Label>
          <div class="relative flex items-center">
            <Input
              :id="botTokenId"
              v-model="botToken"
              data-admin-config-input="botToken"
              :type="showSecret ? 'text' : 'password'"
              autocomplete="off"
              :placeholder="isSlackChannel ? 'xoxb-…' : 'Paste bot token'"
              class="pr-11"
              :disabled="busy"
            />
            <Button
              type="button"
              variant="ghost"
              size="icon"
              data-admin-config-toggle-visibility
              class="absolute right-1 size-9 text-muted-foreground"
              :aria-label="showSecret ? 'Hide token' : 'Show token'"
              :disabled="busy"
              @click="showSecret = !showSecret"
            >
              <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
              <Eye v-else class="size-4" aria-hidden="true" />
            </Button>
          </div>
        </div>

        <div v-if="isSlackChannel" class="flex flex-col gap-1.5">
          <Label :for="appTokenId">App-Level Token (xapp-…)</Label>
          <Input
            :id="appTokenId"
            v-model="appToken"
            data-admin-config-input="appToken"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="off"
            placeholder="xapp-…"
            :disabled="busy"
          />
        </div>
      </template>

      <!-- HTTP MCP Bearer/Header Secret -->
      <div v-if="needsHttpMcpSecret" class="flex flex-col gap-1.5">
        <Label :for="mcpSecretId">
          {{ configRequest.mcpAuthKind === 'header' && configRequest.mcpAuthHeaderName ? configRequest.mcpAuthHeaderName : 'Bearer token' }}
        </Label>
        <div class="relative flex items-center">
          <Input
            :id="mcpSecretId"
            v-model="mcpSecret"
            data-admin-config-input="mcpSecret"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="off"
            placeholder="Paste token or secret"
            class="pr-11"
            :disabled="busy"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon"
            data-admin-config-toggle-visibility
            class="absolute right-1 size-9 text-muted-foreground"
            :aria-label="showSecret ? 'Hide secret' : 'Show secret'"
            :disabled="busy"
            @click="showSecret = !showSecret"
          >
            <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
            <Eye v-else class="size-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      <!-- Dynamic stdio MCP secret env inputs -->
      <div
        v-for="envKey in configRequest.mcpSecretEnvKeys"
        :key="envKey"
        class="flex flex-col gap-1.5"
      >
        <Label :for="`${uid}-env-${envKey}`" class="font-mono text-xs">{{ envKey }}</Label>
        <div class="relative flex items-center">
          <Input
            :id="`${uid}-env-${envKey}`"
            :model-value="secretEnvValues[envKey] ?? ''"
            :data-admin-config-env-input="envKey"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="off"
            :placeholder="`Enter ${envKey}`"
            class="pr-11"
            :disabled="busy"
            @update:model-value="onSecretEnvInput(envKey, $event)"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon"
            data-admin-config-toggle-visibility
            class="absolute right-1 size-9 text-muted-foreground"
            :aria-label="showSecret ? 'Hide secrets' : 'Show secrets'"
            :disabled="busy"
            @click="showSecret = !showSecret"
          >
            <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
            <Eye v-else class="size-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      <!-- Provider optional model + switch agent toggle -->
      <div v-if="showSwitchAgent" class="flex flex-col gap-2 rounded-xl border border-notice-border/60 bg-card/60 p-3">
        <div class="flex items-center gap-2">
          <Checkbox
            :id="switchAgentId"
            :model-value="switchAgent"
            data-admin-config-switch-agent
            :disabled="busy"
            @update:model-value="switchAgent = Boolean($event)"
          />
          <Label :for="switchAgentId" class="cursor-pointer text-sm">
            Switch <span class="font-medium">@{{ configRequest.switchAgentId || configRequest.agent }}</span> to this provider
          </Label>
        </div>
        <div v-if="switchAgent" class="flex flex-col gap-1">
          <Label :for="modelId" class="text-xs text-muted-foreground">Model ID</Label>
          <Input
            :id="modelId"
            v-model="model"
            data-admin-config-input="model"
            type="text"
            autocomplete="off"
            placeholder="e.g. claude-sonnet-4-6"
            :disabled="busy"
          />
        </div>
      </div>

      <!-- MCP auto-enable tools toggle -->
      <div
        v-if="configRequest.target === 'mcp_server' && configRequest.mcpAuthKind !== 'oauth'"
        class="flex items-center gap-2 rounded-xl border border-notice-border/60 bg-card/60 px-3 py-2"
      >
        <Checkbox
          :id="autoEnableId"
          :model-value="autoEnableTools"
          data-admin-config-auto-enable
          :disabled="busy"
          @update:model-value="autoEnableTools = Boolean($event)"
        />
        <Label :for="autoEnableId" class="cursor-pointer text-sm">
          Enable discovered tools on <span class="font-medium">@{{ configRequest.agent }}</span>
        </Label>
      </div>

      <p
        v-if="displayedError"
        data-admin-config-error
        role="alert"
        class="text-sm font-medium text-destructive"
      >
        {{ displayedError }}
      </p>

      <div class="flex flex-wrap items-center gap-2 pt-0.5">
        <Button data-admin-config-submit type="submit" size="lg" class="min-h-10" :disabled="busy">
          {{ primaryButtonLabel }}
        </Button>
        <Button
          v-if="configRequest.canCancel"
          data-admin-config-cancel
          type="button"
          size="lg"
          variant="outline"
          class="min-h-10"
          :disabled="busy"
          @click="$emit('cancel')"
        >
          Cancel
        </Button>
      </div>
    </form>

    <div
      v-else-if="configRequest.status === 'pending'"
      class="flex flex-wrap items-center justify-between gap-2 text-sm text-notice-foreground/80"
    >
      <p data-admin-config-waiting>Waiting for an organization administrator to complete this setup.</p>
      <Button
        v-if="configRequest.canCancel"
        data-admin-config-cancel
        type="button"
        size="sm"
        variant="outline"
        :disabled="busy"
        @click="$emit('cancel')"
      >
        Cancel
      </Button>
    </div>

    <p
      v-else-if="configRequest.status === 'submitted'"
      data-admin-config-outcome
      class="text-sm font-medium text-status-success"
    >
      ✓ {{ configRequest.outcomeSummary || 'Configuration saved and applied.' }}
    </p>

    <p v-else-if="configRequest.status === 'cancelled'" data-admin-config-outcome class="flex items-center gap-1.5 text-sm text-muted-foreground">
      <X class="size-4 shrink-0" aria-hidden="true" />
      Configuration request cancelled — no changes were saved.
    </p>
  </Alert>
</template>
