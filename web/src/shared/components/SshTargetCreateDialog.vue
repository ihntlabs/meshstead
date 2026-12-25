<script setup lang="ts">
import { Check, CheckCircle2, Copy, KeyRound, Loader2, ShieldAlert, Terminal, XCircle } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, useId, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import {
  createAdminSshTarget,
  createPersonalSshTarget,
  probeAdminSshHost,
  probePersonalSshHost,
  testAdminSshTarget,
  testPersonalSshTarget,
  type AdminSshTargetView,
  type PersonalSshTargetView,
  type SshHostProbeView,
  type SshTargetTestView,
} from '@/shared/api/sshTargetsApi'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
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
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import { Textarea } from '@/shared/ui/textarea'

type SavedTarget = AdminSshTargetView | PersonalSshTargetView

const props = defineProps<{
  mode: 'admin' | 'personal'
}>()

const emit = defineEmits<{
  saved: [target: SavedTarget]
  tested: []
}>()

const open = defineModel<boolean>('open', { default: false })

const nameId = useId()
const hostId = useId()
const portId = useId()
const userId = useId()
const rootId = useId()
const keyGenRadioId = useId()
const keyPasteRadioId = useId()
const privateKeyId = useId()
const selfHostId = useId()

const step = shallowRef<'form' | 'fingerprint' | 'created'>('form')
const name = shallowRef('')
const host = shallowRef('')
const port = shallowRef('22')
const username = shallowRef('')
const rootPath = shallowRef('')
const keyMode = shallowRef<'generate' | 'paste'>('generate')
const privateKeyPem = shallowRef('')
const allowSelfHost = shallowRef(false)

const busy = shallowRef(false)
const error = shallowRef<string | null>(null)
const probeResult = shallowRef<SshHostProbeView | null>(null)
const createdTarget = shallowRef<SavedTarget | null>(null)
const testResult = shallowRef<SshTargetTestView | null>(null)
const testing = shallowRef(false)

const { copy, copied } = useClipboard()

function reset() {
  step.value = 'form'
  name.value = ''
  host.value = ''
  port.value = '22'
  username.value = ''
  rootPath.value = ''
  keyMode.value = 'generate'
  privateKeyPem.value = ''
  allowSelfHost.value = false
  busy.value = false
  error.value = null
  probeResult.value = null
  createdTarget.value = null
  testResult.value = null
  testing.value = false
}

watch(open, (isOpen) => {
  if (isOpen) reset()
})

const parsedPort = computed(() => {
  const n = Number.parseInt(port.value.trim(), 10)
  return Number.isFinite(n) && n >= 1 && n <= 65535 ? n : null
})

const canProbe = computed(() => {
  if (busy.value) return false
  if (!name.value.trim() || !host.value.trim() || !username.value.trim() || !rootPath.value.trim()) return false
  if (!parsedPort.value) return false
  if (keyMode.value === 'paste' && !privateKeyPem.value.trim()) return false
  return true
})

async function handleProbe() {
  if (!canProbe.value || !parsedPort.value) return
  error.value = null
  busy.value = true
  try {
    const res = props.mode === 'admin'
      ? await probeAdminSshHost({ host: host.value.trim(), port: parsedPort.value, allowSelfHost: allowSelfHost.value })
      : await probePersonalSshHost({ host: host.value.trim(), port: parsedPort.value })
    probeResult.value = res
    step.value = 'fingerprint'
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not probe SSH host fingerprint.'
  } finally {
    busy.value = false
  }
}

async function handleSave() {
  if (!probeResult.value || !parsedPort.value || busy.value) return
  error.value = null
  busy.value = true
  try {
    const base = {
      name: name.value.trim(),
      host: host.value.trim(),
      port: parsedPort.value,
      username: username.value.trim(),
      rootPath: rootPath.value.trim(),
      generateKey: keyMode.value === 'generate',
      privateKeyPem: keyMode.value === 'paste' ? privateKeyPem.value.trim() : null,
      pinnedHostKeyType: probeResult.value.keyType,
      pinnedHostKeyBase64: probeResult.value.keyBase64,
    }
    const saved = props.mode === 'admin'
      ? await createAdminSshTarget({ ...base, allowSelfHost: allowSelfHost.value })
      : await createPersonalSshTarget(base)
    createdTarget.value = saved
    privateKeyPem.value = ''
    step.value = 'created'
    emit('saved', saved)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not save SSH target.'
  } finally {
    busy.value = false
  }
}

async function handleTest() {
  if (!createdTarget.value || testing.value) return
  testing.value = true
  testResult.value = null
  try {
    const res = props.mode === 'admin'
      ? await testAdminSshTarget(createdTarget.value.id)
      : await testPersonalSshTarget(createdTarget.value.id)
    testResult.value = res
    emit('tested')
  } catch (e) {
    testResult.value = {
      ok: false,
      message: e instanceof ApiError ? e.message : 'Connection test failed.',
      verifiedAt: null,
    }
  } finally {
    testing.value = false
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-lg" data-ssh-create-dialog>
      <DialogHeader>
        <DialogTitle class="flex items-center gap-2">
          <Terminal class="size-4 text-primary" aria-hidden="true" />
          {{
            step === 'created'
              ? 'Authorize public key'
              : step === 'fingerprint'
                ? 'Verify host fingerprint'
                : mode === 'admin'
                  ? 'Add SSH target'
                  : 'Add personal SSH target'
          }}
        </DialogTitle>
        <DialogDescription>
          {{
            step === 'created'
              ? 'Add the generated public key to ~/.ssh/authorized_keys on the remote host, then test the connection.'
              : step === 'fingerprint'
                ? 'Confirm this SSH host key matches the remote server before pinning it.'
                : 'Connect an agentless remote server over SSH with pinned host fingerprints and memory-only keys.'
          }}
        </DialogDescription>
      </DialogHeader>

      <p v-if="error" data-ssh-dialog-error role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-xs font-medium text-destructive">
        {{ error }}
      </p>

      <!-- Step 1: Host & Key Details -->
      <form v-if="step === 'form'" class="space-y-3.5" @submit.prevent="handleProbe">
        <div class="grid gap-3 sm:grid-cols-2">
          <div class="space-y-1.5 sm:col-span-2">
            <Label :for="nameId">Target name</Label>
            <Input :id="nameId" v-model="name" data-ssh-name placeholder="build-box" maxlength="80" autocorrect="off" autocapitalize="off" spellcheck="false" required />
          </div>
          <div class="space-y-1.5">
            <Label :for="hostId">Host</Label>
            <Input :id="hostId" v-model="host" data-ssh-host placeholder="server.example.com" autocorrect="off" autocapitalize="off" spellcheck="false" required />
          </div>
          <div class="space-y-1.5">
            <Label :for="portId">Port</Label>
            <Input :id="portId" v-model="port" data-ssh-port type="number" min="1" max="65535" required />
          </div>
          <div class="space-y-1.5">
            <Label :for="userId">Username</Label>
            <Input :id="userId" v-model="username" data-ssh-username placeholder="deploy" autocorrect="off" autocapitalize="off" spellcheck="false" required />
          </div>
          <div class="space-y-1.5">
            <Label :for="rootId">Root path</Label>
            <Input :id="rootId" v-model="rootPath" data-ssh-root-path placeholder="/srv/my-app" autocorrect="off" autocapitalize="off" spellcheck="false" required />
          </div>
        </div>

        <div class="space-y-2 border-t border-border/60 pt-3">
          <Label>SSH key</Label>
          <RadioGroup :model-value="keyMode" class="gap-2" aria-label="SSH key mode" @update:model-value="(v) => { keyMode = v as 'generate' | 'paste' }">
            <label :for="keyGenRadioId" class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border px-3 py-2.5 pointer-coarse:min-h-11">
              <RadioGroupItem :id="keyGenRadioId" value="generate" data-ssh-key-generate class="mt-0.5" />
              <div class="min-w-0">
                <p class="text-sm font-medium text-foreground">Generate Ed25519 key in Meshstead <span class="text-xs font-normal text-primary">(Recommended)</span></p>
                <p class="text-xs text-muted-foreground">Private key is sealed server-side and never leaves Meshstead core.</p>
              </div>
            </label>
            <label :for="keyPasteRadioId" class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border px-3 py-2.5 pointer-coarse:min-h-11">
              <RadioGroupItem :id="keyPasteRadioId" value="paste" data-ssh-key-paste class="mt-0.5" />
              <div class="min-w-0">
                <p class="text-sm font-medium text-foreground">Paste unencrypted private key</p>
                <p class="text-xs text-muted-foreground">Sealed in the vault and loaded strictly in memory during commands.</p>
              </div>
            </label>
          </RadioGroup>

          <div v-if="keyMode === 'paste'" class="space-y-1.5 pt-1">
            <Label :for="privateKeyId">Unencrypted PEM / OpenSSH private key</Label>
            <Textarea
              :id="privateKeyId"
              v-model="privateKeyPem"
              data-ssh-private-key
              class="min-h-24 font-mono text-xs"
              autocomplete="off"
              autocorrect="off"
              autocapitalize="off"
              spellcheck="false"
              placeholder="-----BEGIN OPENSSH PRIVATE KEY-----"
            />
          </div>
        </div>

        <label v-if="mode === 'admin'" :for="selfHostId" class="flex cursor-pointer items-start gap-2.5 rounded-lg border border-border bg-muted/20 px-3 py-2.5 pointer-coarse:min-h-11">
          <Checkbox :id="selfHostId" v-model="allowSelfHost" data-ssh-allow-self-host class="mt-0.5" />
          <div class="min-w-0">
            <p class="text-sm font-medium text-foreground">Allow self-host address</p>
            <p class="text-xs text-muted-foreground">Permit connecting to this host when it shares the Meshstead server's own LAN/host IP.</p>
          </div>
        </label>

        <DialogFooter class="pt-1">
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" @click="open = false">Cancel</Button>
          <Button type="submit" data-ssh-probe-btn class="pointer-coarse:min-h-11" :disabled="!canProbe">
            <Loader2 v-if="busy" class="size-4 animate-spin" aria-hidden="true" />
            {{ busy ? 'Probing…' : 'Verify host fingerprint' }}
          </Button>
        </DialogFooter>
      </form>

      <!-- Step 2: TOFU Fingerprint Confirmation -->
      <div v-else-if="step === 'fingerprint' && probeResult" class="space-y-3.5" data-ssh-fingerprint-step>
        <div class="space-y-2.5 rounded-xl border border-border bg-muted/30 p-3.5">
          <div class="flex flex-wrap items-center gap-2">
            <KeyRound class="size-4 text-primary" aria-hidden="true" />
            <span class="font-mono text-xs font-semibold text-foreground">{{ username }}@{{ probeResult.host }}:{{ probeResult.port }}</span>
            <Badge variant="outline" class="font-mono text-[0.6875rem]">{{ probeResult.keyType }}</Badge>
            <Badge v-if="probeResult.isInternalHost" variant="secondary" class="text-[0.6875rem]">Internal host</Badge>
          </div>
          <div class="space-y-1">
            <p class="text-[0.6875rem] font-medium tracking-wide text-muted-foreground uppercase">Fingerprint</p>
            <code data-ssh-fingerprint-value class="block rounded-lg border border-border bg-background px-3 py-2 font-mono text-xs break-all text-foreground">{{ probeResult.fingerprint }}</code>
          </div>
          <div v-if="probeResult.resolvedAddresses.length > 0" class="space-y-1">
            <p class="text-[0.6875rem] font-medium tracking-wide text-muted-foreground uppercase">Resolved addresses</p>
            <p class="font-mono text-xs text-muted-foreground">{{ probeResult.resolvedAddresses.join(', ') }}</p>
          </div>
        </div>

        <div role="status" class="flex items-start gap-2.5 rounded-xl border border-notice-border bg-notice px-3.5 py-2.5 text-xs text-notice-foreground">
          <ShieldAlert class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
          <p>
            Compare this fingerprint against the remote server before trusting it:
            <code class="mt-1 block font-mono text-[0.6875rem]">ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub</code>
          </p>
        </div>

        <DialogFooter>
          <Button type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="busy" @click="step = 'form'">Back</Button>
          <Button type="button" data-ssh-trust-save-btn class="pointer-coarse:min-h-11" :disabled="busy" @click="handleSave">
            <Loader2 v-if="busy" class="size-4 animate-spin" aria-hidden="true" />
            {{ busy ? 'Saving…' : 'Trust fingerprint & save' }}
          </Button>
        </DialogFooter>
      </div>

      <!-- Step 3: Post-save authorized_keys + Test -->
      <div v-else-if="step === 'created' && createdTarget" class="space-y-3.5" data-ssh-created-step>
        <div class="space-y-1.5">
          <p class="text-xs font-medium text-muted-foreground">Add this line to <code class="font-mono text-foreground">~/.ssh/authorized_keys</code> for <code class="font-mono text-foreground">{{ createdTarget.username }}</code>:</p>
          <div class="flex items-start gap-2 rounded-xl border border-border bg-muted/40 p-2.5">
            <code data-ssh-public-key-line class="min-w-0 flex-1 font-mono text-xs break-all text-foreground">{{ createdTarget.publicKeyLine }}</code>
            <Button
              type="button"
              variant="outline"
              size="icon"
              data-ssh-copy-created-pubkey
              class="size-8 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
              aria-label="Copy public key"
              @click="copy(createdTarget.publicKeyLine)"
            >
              <Check v-if="copied" class="size-4 text-status-success" aria-hidden="true" />
              <Copy v-else class="size-4" aria-hidden="true" />
            </Button>
          </div>
        </div>

        <div
          v-if="testResult"
          data-ssh-created-test-result
          role="status"
          :class="[
            'flex items-start gap-2 rounded-xl border px-3 py-2.5 text-xs font-medium',
            testResult.ok ? 'border-status-success/40 bg-status-success/10 text-status-success' : 'border-destructive/40 bg-destructive/10 text-destructive',
          ]"
        >
          <CheckCircle2 v-if="testResult.ok" class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <XCircle v-else class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span class="min-w-0 break-words">{{ testResult.message }}</span>
        </div>

        <DialogFooter>
          <Button type="button" variant="outline" data-ssh-test-created-btn class="pointer-coarse:min-h-11" :disabled="testing" @click="handleTest">
            <Loader2 v-if="testing" class="size-4 animate-spin" aria-hidden="true" />
            {{ testing ? 'Testing…' : 'Test connection' }}
          </Button>
          <Button type="button" data-ssh-done-btn class="pointer-coarse:min-h-11" @click="open = false">Done</Button>
        </DialogFooter>
      </div>
    </DialogContent>
  </Dialog>
</template>
