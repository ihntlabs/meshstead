<script setup lang="ts">
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { type OrgSettingsView, updateAdminOrgAuditRetention } from '../api'

const props = defineProps<{
  org: OrgSettingsView | undefined
  loading: boolean
}>()

const queryClient = useQueryClient()

const RETENTION_PRESETS = new Set([0, 90, 180, 365, 2555])
const savedRetentionDays = shallowRef(0)
const retentionPreset = shallowRef('0')
const customRetentionDays = shallowRef('365')
const retentionError = shallowRef<string | null>(null)
const hydrated = shallowRef(false)
const confirmShortenOpen = shallowRef(false)
const pendingShortenDays = shallowRef<number | null>(null)

const retentionPresetId = useId()
const retentionCustomDaysId = useId()

function syncRetentionFromDays(days: number) {
  savedRetentionDays.value = days
  if (RETENTION_PRESETS.has(days)) {
    retentionPreset.value = String(days)
    customRetentionDays.value = days > 0 ? String(days) : '365'
  } else {
    retentionPreset.value = 'custom'
    customRetentionDays.value = String(days)
  }
}

watch(
  () => props.org,
  (v) => {
    if (!v || hydrated.value) return
    hydrated.value = true
    syncRetentionFromDays(v.auditRetentionDays ?? 0)
  },
  { immediate: true },
)

const parsedRetentionDays = computed<number | null>(() => {
  if (retentionPreset.value !== 'custom') {
    return Number(retentionPreset.value)
  }
  const raw = String(customRetentionDays.value ?? '').trim()
  if (!/^\d+$/.test(raw)) return null
  const num = Number(raw)
  return Number.isInteger(num) && num >= 1 && num <= 3650 ? num : null
})

const customRetentionInvalid = computed(
  () => retentionPreset.value === 'custom' && parsedRetentionDays.value === null,
)

function isShorteningRetention(currentDays: number, nextDays: number): boolean {
  if (nextDays === 0) return false
  if (currentDays === 0) return nextDays > 0
  return nextDays < currentDays
}

function formatDays(days: number): string {
  if (days === 0) return 'keeping indefinitely'
  return `${days} ${days === 1 ? 'day' : 'days'}`
}

const shortenDescription = computed(() => {
  const next = pendingShortenDays.value ?? parsedRetentionDays.value ?? 365
  const action = savedRetentionDays.value === 0
    ? `Enabling a ${formatDays(next)} audit retention window`
    : `Lowering audit retention from ${formatDays(savedRetentionDays.value)} to ${formatDays(next)}`
  return `${action} will permanently delete organization, room, agent, and network destination audit log records older than ${formatDays(next)} on the next daily sweep.`
})

const retentionMutation = useMutation({
  mutationFn: (days: number) => updateAdminOrgAuditRetention(days),
  onMutate: () => {
    retentionError.value = null
  },
  onSuccess: (updated) => {
    confirmShortenOpen.value = false
    pendingShortenDays.value = null
    const nextSaved = updated.auditRetentionDays ?? 0
    syncRetentionFromDays(nextSaved)
    toast.success(
      nextSaved === 0
        ? 'Audit logs will be kept indefinitely.'
        : `Audit log retention set to ${nextSaved} ${nextSaved === 1 ? 'day' : 'days'}.`,
    )
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
    void queryClient.invalidateQueries({ queryKey: keys.adminAudit.root() })
  },
  onError: (e) => {
    confirmShortenOpen.value = false
    pendingShortenDays.value = null
    const message = e instanceof ApiError ? e.message : 'Could not update audit log retention.'
    retentionError.value = message
    toast.error(message)
  },
})

const canSaveRetention = computed(
  () => !retentionMutation.isPending.value && parsedRetentionDays.value !== null,
)

function submitRetention() {
  const nextDays = parsedRetentionDays.value
  if (nextDays === null) return
  if (isShorteningRetention(savedRetentionDays.value, nextDays)) {
    pendingShortenDays.value = nextDays
    confirmShortenOpen.value = true
    return
  }
  retentionMutation.mutate(nextDays)
}

function confirmShortenRetention() {
  if (pendingShortenDays.value === null) return
  retentionMutation.mutate(pendingShortenDays.value)
}
</script>

<template>
  <Card data-audit-retention-card>
    <CardHeader>
      <CardTitle>Audit log retention</CardTitle>
      <CardDescription>
        Administrative audit logs (organization, room, agent, and network destination changes) are kept indefinitely by default. Set a retention window to prune older audit records during the daily sweep.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div v-if="loading" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading audit log retention setting">
        <Skeleton class="h-10 w-full rounded-xl" />
      </div>
      <form v-else @submit.prevent="submitRetention">
        <FieldGroup>
          <p
            v-if="retentionError"
            data-audit-retention-error
            role="alert"
            class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
          >
            {{ retentionError }}
          </p>
          <Field>
            <FieldLabel :for="retentionPresetId">Retention window</FieldLabel>
            <Select v-model="retentionPreset">
              <SelectTrigger :id="retentionPresetId" data-audit-retention-select class="w-full pointer-coarse:min-h-11">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="0">Keep indefinitely (default)</SelectItem>
                  <SelectItem value="90">90 days</SelectItem>
                  <SelectItem value="180">180 days</SelectItem>
                  <SelectItem value="365">365 days</SelectItem>
                  <SelectItem value="2555">7 years</SelectItem>
                  <SelectItem value="custom">Custom (1–3,650 days)…</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
          </Field>
          <Field v-if="retentionPreset === 'custom'" :data-invalid="customRetentionInvalid || undefined">
            <FieldLabel :for="retentionCustomDaysId">Custom retention (days)</FieldLabel>
            <Input
              :id="retentionCustomDaysId"
              v-model="customRetentionDays"
              data-audit-retention-custom
              type="number"
              min="1"
              max="3650"
              inputmode="numeric"
              class="pointer-coarse:min-h-11"
              :aria-invalid="customRetentionInvalid || undefined"
              required
            />
            <FieldDescription>Enter a number between 1 and 3,650 days.</FieldDescription>
          </Field>
          <Button
            type="submit"
            size="lg"
            data-audit-retention-save
            class="self-start pointer-coarse:min-h-11"
            :disabled="!canSaveRetention"
          >
            {{ retentionMutation.isPending.value ? 'Saving…' : 'Save retention' }}
          </Button>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="confirmShortenOpen"
    :title="savedRetentionDays === 0 ? 'Enable audit log pruning?' : 'Shorten audit log retention?'"
    :description="shortenDescription"
    :confirm-label="savedRetentionDays === 0 ? 'Enable pruning' : 'Shorten retention'"
    confirming-label="Saving…"
    variant="destructive"
    :busy="retentionMutation.isPending.value"
    confirm-test-id="confirm-shorten-audit-retention"
    @confirm="confirmShortenRetention"
  />
</template>
