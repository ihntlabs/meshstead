<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { Check, ChevronsUpDown } from '@lucide/vue'
import { computed, ref, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Popover, PopoverContent, PopoverTrigger } from '@/shared/ui/popover'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import DownloadMyDataCard from '../components/DownloadMyDataCard.vue'
import ProfileEmailCard from '../components/ProfileEmailCard.vue'
import { getMyProfile, updateMyProfile, type UnitPreference } from '../profileApi'

const FALLBACK_TIME_ZONES = [
  'UTC',
  'America/New_York',
  'America/Chicago',
  'America/Denver',
  'America/Los_Angeles',
  'America/Phoenix',
  'America/Anchorage',
  'Pacific/Honolulu',
  'America/Toronto',
  'America/Vancouver',
  'America/Mexico_City',
  'America/Sao_Paulo',
  'Europe/London',
  'Europe/Dublin',
  'Europe/Paris',
  'Europe/Berlin',
  'Europe/Amsterdam',
  'Europe/Madrid',
  'Europe/Rome',
  'Europe/Zurich',
  'Europe/Stockholm',
  'Europe/Warsaw',
  'Europe/Athens',
  'Asia/Dubai',
  'Asia/Kolkata',
  'Asia/Bangkok',
  'Asia/Singapore',
  'Asia/Shanghai',
  'Asia/Tokyo',
  'Asia/Seoul',
  'Australia/Sydney',
  'Australia/Melbourne',
  'Pacific/Auckland',
]

const MAX_ABOUT_LENGTH = 500

const queryClient = useQueryClient()
const session = useSession()

const profileQuery = useQuery({
  queryKey: keys.profile.mine(),
  queryFn: getMyProfile,
})

const displayName = ref('')
const timeZone = ref('America/New_York')
const location = ref('')
const units = ref<UnitPreference>('Auto')
const about = ref('')
const refusal = ref<string | null>(null)

let initialized = false
watch(
  () => profileQuery.data.value,
  (p) => {
    if (!p || initialized) return
    initialized = true
    displayName.value = p.displayName
    timeZone.value = p.timeZone
    location.value = p.location ?? ''
    units.value = p.units
    about.value = p.about ?? ''
  },
  { immediate: true },
)

const supportedZones = computed<string[]>(() => {
  let list: string[] = []
  try {
    const intlWithSupported = Intl as typeof Intl & { supportedValuesOf?: (key: string) => string[] }
    if (typeof intlWithSupported.supportedValuesOf === 'function') {
      list = intlWithSupported.supportedValuesOf('timeZone')
    }
  } catch {
    list = []
  }
  const base = list.length > 0 ? list : FALLBACK_TIME_ZONES
  const set = new Set(base)
  if (timeZone.value && !set.has(timeZone.value)) {
    return [timeZone.value, ...base]
  }
  return base
})

const detectedTimeZone = computed<string | null>(() => {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || null
  } catch {
    return null
  }
})

const tzOpen = shallowRef(false)
const tzSearch = shallowRef('')

const filteredZones = computed<string[]>(() => {
  const q = tzSearch.value.trim().toLowerCase()
  if (!q) return supportedZones.value
  return supportedZones.value.filter((tz) => {
    const lower = tz.toLowerCase()
    if (lower.includes(q)) return true
    return lower.replaceAll('_', ' ').replaceAll('/', ' ').includes(q)
  })
})

function selectTimeZone(tz: string) {
  timeZone.value = tz
  refusal.value = null
  tzSearch.value = ''
  tzOpen.value = false
}

function selectFirstFilteredZone() {
  const first = filteredZones.value[0]
  if (first) selectTimeZone(first)
}

function useBrowserTimeZone() {
  if (!detectedTimeZone.value) return
  timeZone.value = detectedTimeZone.value
  refusal.value = null
}

const loadError = computed(() => {
  const e = profileQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Your profile could not be loaded.'
})

const save = useMutation({
  mutationFn: () =>
    updateMyProfile({
      displayName: displayName.value.trim(),
      timeZone: timeZone.value.trim(),
      location: location.value.trim() || null,
      units: units.value,
      about: about.value.trim() || null,
    }),
  onMutate: () => {
    refusal.value = null
  },
  onSuccess: async (saved) => {
    displayName.value = saved.displayName
    timeZone.value = saved.timeZone
    location.value = saved.location ?? ''
    units.value = saved.units
    about.value = saved.about ?? ''
    queryClient.setQueryData(keys.profile.mine(), saved)
    if (session.me) {
      session.me = { ...session.me, displayName: saved.displayName }
    }
    toast.success('Profile saved.')
    await queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e instanceof Error ? e.message : 'Could not save profile.')
  },
})

function submit() {
  if (save.isPending.value) return
  save.mutate()
}
</script>

<template>
  <div class="flex flex-col gap-6">
    <Card>
    <CardHeader>
      <CardTitle>Profile</CardTitle>
      <CardDescription>
        Personal details and standing preferences shared with your agents when you talk to them.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <p
        v-if="loadError"
        data-error
        role="alert"
        class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
      >
        {{ loadError }}
      </p>
      <div v-else-if="profileQuery.isPending.value" class="flex flex-col gap-4" aria-busy="true">
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-11 w-full rounded-lg" />
        <Skeleton class="h-24 w-full rounded-lg" />
      </div>
      <form v-else novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel for="profile-display-name">Display name</FieldLabel>
            <Input
              id="profile-display-name"
              v-model="displayName"
              type="text"
              maxlength="80"
              required
              @input="refusal = null"
            />
          </Field>

          <Field>
            <div class="flex flex-wrap items-center justify-between gap-2">
              <FieldLabel for="profile-timezone">Time zone</FieldLabel>
              <Button
                v-if="detectedTimeZone"
                type="button"
                variant="outline"
                size="sm"
                data-use-browser-timezone
                @click="useBrowserTimeZone"
              >
                Use browser time zone
              </Button>
            </div>
            <Popover v-model:open="tzOpen">
              <PopoverTrigger as-child>
                <Button
                  id="profile-timezone"
                  type="button"
                  variant="outline"
                  role="combobox"
                  data-timezone-trigger
                  :aria-expanded="tzOpen"
                  class="w-full justify-between font-normal pointer-coarse:min-h-11"
                >
                  <span class="truncate">{{ timeZone || 'Select time zone' }}</span>
                  <ChevronsUpDown class="size-4 shrink-0 opacity-50" aria-hidden="true" />
                </Button>
              </PopoverTrigger>
              <PopoverContent align="start" class="w-80 max-w-[calc(100vw-2rem)] p-2">
                <div class="flex flex-col gap-2">
                  <Input
                    v-model="tzSearch"
                    data-timezone-search
                    type="search"
                    aria-label="Search time zone"
                    placeholder="Search time zone (e.g. New York, Tokyo)…"
                    autocorrect="off"
                    autocapitalize="none"
                    spellcheck="false"
                    @keydown.enter.prevent="selectFirstFilteredZone"
                  />
                  <div
                    v-if="filteredZones.length === 0"
                    data-timezone-empty
                    class="px-2.5 py-3 text-center text-sm text-muted-foreground"
                  >
                    No matching time zones.
                  </div>
                  <div
                    v-else
                    role="listbox"
                    aria-label="Time zones"
                    class="max-h-60 overflow-y-auto"
                  >
                    <button
                      v-for="tz in filteredZones"
                      :key="tz"
                      type="button"
                      role="option"
                      :data-timezone-option="tz"
                      :aria-selected="tz === timeZone"
                      class="flex w-full items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-left text-sm hover:bg-accent hover:text-accent-foreground focus-visible:outline-2 focus-visible:outline-ring pointer-coarse:min-h-11"
                      @click="selectTimeZone(tz)"
                    >
                      <span class="truncate">{{ tz }}</span>
                      <Check v-if="tz === timeZone" class="size-4 shrink-0 text-primary" aria-hidden="true" />
                    </button>
                  </div>
                </div>
              </PopoverContent>
            </Popover>
          </Field>

          <Field>
            <FieldLabel for="profile-location">Default location</FieldLabel>
            <Input
              id="profile-location"
              v-model="location"
              type="text"
              maxlength="120"
              placeholder="e.g. Austin, TX"
              @input="refusal = null"
            />
            <FieldDescription>
              Used by agents for local questions like weather or nearby places when you don't specify a location.
            </FieldDescription>
          </Field>

          <Field>
            <FieldLabel for="profile-units">Units</FieldLabel>
            <Select v-model="units" @update:model-value="refusal = null">
              <SelectTrigger id="profile-units" class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="Auto">Auto (infer from location)</SelectItem>
                  <SelectItem value="Imperial">US / Imperial (°F, miles)</SelectItem>
                  <SelectItem value="Metric">Metric (°C, km)</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
          </Field>

          <Field>
            <div class="flex items-center justify-between gap-2">
              <FieldLabel for="profile-about">About you &amp; preferences</FieldLabel>
              <span class="text-xs text-muted-foreground tabular-nums">{{ about.length }} / {{ MAX_ABOUT_LENGTH }}</span>
            </div>
            <Textarea
              id="profile-about"
              v-model="about"
              rows="4"
              :maxlength="MAX_ABOUT_LENGTH"
              placeholder="e.g. Software engineer. Prefer concise answers with bullet points and no filler."
              @input="refusal = null"
            />
            <FieldDescription>
              Standing context and communication preferences applied across your threads. Never enter passwords or API keys here; use Secrets &amp; API Keys → Secrets instead.
            </FieldDescription>
          </Field>

          <FieldError v-if="refusal" role="alert">{{ refusal }}</FieldError>

          <div class="pt-2">
            <Button type="submit" :disabled="save.isPending.value">
              {{ save.isPending.value ? 'Saving…' : 'Save profile' }}
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>

    <ProfileEmailCard />

    <DownloadMyDataCard />
  </div>
</template>
