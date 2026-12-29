<script setup lang="ts">
import { Globe, History, Lock, Trash2, Users } from '@lucide/vue'
import { computed, ref, shallowRef, useId, watch } from 'vue'
import type { OrgGroup } from '@/features/admin/groupsApi'
import { ApiError } from '@/shared/api/client'
import { shortWhen } from '@/shared/lib/time'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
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
import { Textarea } from '@/shared/ui/textarea'
import { APP_ICON_LABELS, formatBytes, resolveAppIcon } from '../lib/appIcons'
import {
  APP_ICON_NAMES,
  type AppDetailView,
  type AppIconName,
  type AppScopeKind,
  type UpdateAppInput,
} from '../types'

const props = withDefaults(defineProps<{
  app: AppDetailView | null
  groups: OrgGroup[]
  saving?: boolean
  rollingBack?: boolean
  deleting?: boolean
  error?: unknown
}>(), {
  saving: false,
  rollingBack: false,
  deleting: false,
})

const emit = defineEmits<{
  save: [input: UpdateAppInput]
  rollback: [version: number]
  delete: []
}>()

const open = defineModel<boolean>('open', { default: false })

const nameId = useId()
const descId = useId()
const iconLabelId = useId()
const scopeLabelId = useId()
const viewersCanEditId = useId()

const name = ref('')
const description = ref('')
const icon = ref<AppIconName>('layout-grid')
const scopeKind = ref<AppScopeKind>('Personal')
const viewersCanEditData = ref(false)
const groupIds = shallowRef<string[]>([])
const deleteConfirmOpen = ref(false)

watch(
  [open, () => props.app],
  ([isOpen, app]) => {
    if (!isOpen) {
      deleteConfirmOpen.value = false
      return
    }
    if (!app) return
    name.value = app.name
    description.value = app.description
    icon.value = (APP_ICON_NAMES.includes(app.icon as AppIconName) ? app.icon : 'layout-grid') as AppIconName
    scopeKind.value = app.scopeKind
    viewersCanEditData.value = app.viewersCanEditData ?? false
    groupIds.value = [...app.groupIds]
  },
  { immediate: true },
)

const scopeOptions = [
  { value: 'Personal' as const, label: 'Just me', icon: Lock },
  { value: 'Group' as const, label: 'Group', icon: Users },
  { value: 'Org' as const, label: 'Everyone', icon: Globe },
]

const sortedVersions = computed(() =>
  [...(props.app?.versions ?? [])].sort((a, b) => b.version - a.version),
)

const canSave = computed(() => {
  if (props.saving || !name.value.trim()) return false
  if (scopeKind.value === 'Group' && groupIds.value.length === 0) return false
  return true
})

const errorText = computed(() => {
  if (!props.error) return null
  if (props.error instanceof ApiError) return props.error.message
  if (props.error instanceof Error) return props.error.message
  return 'Could not save app changes.'
})

function toggleGroup(groupId: string, checked: boolean | 'indeterminate') {
  const isChecked = checked === true
  const current = groupIds.value
  if (isChecked && !current.includes(groupId)) {
    groupIds.value = [...current, groupId]
  } else if (!isChecked && current.includes(groupId)) {
    groupIds.value = current.filter((id) => id !== groupId)
  }
}

function handleSave() {
  if (!canSave.value) return
  emit('save', {
    name: name.value.trim(),
    description: description.value.trim(),
    icon: icon.value,
    scopeKind: scopeKind.value,
    groupIds: scopeKind.value === 'Group' ? [...groupIds.value] : [],
    viewersCanEditData: scopeKind.value === 'Personal' ? false : viewersCanEditData.value,
  })
}

function handleConfirmDelete() {
  emit('delete')
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg" data-app-settings-dialog>
      <DialogHeader>
        <DialogTitle>App settings</DialogTitle>
        <DialogDescription v-if="app">
          Update details, sharing scope, or version history for {{ app.name }}.
        </DialogDescription>
      </DialogHeader>

      <form v-if="app" class="flex flex-col gap-5" @submit.prevent="handleSave">
        <div class="flex flex-col gap-2">
          <Label :for="nameId">Name</Label>
          <Input :id="nameId" v-model="name" maxlength="80" required data-settings-name />
        </div>

        <div class="flex flex-col gap-2">
          <Label :for="descId">Description</Label>
          <Textarea :id="descId" v-model="description" rows="2" maxlength="300" data-settings-description />
        </div>

        <div class="flex flex-col gap-2">
          <span :id="iconLabelId" class="text-sm font-medium">Icon</span>
          <div role="radiogroup" :aria-labelledby="iconLabelId" class="grid grid-cols-6 gap-1.5">
            <button
              v-for="nameOpt in APP_ICON_NAMES"
              :key="nameOpt"
              type="button"
              role="radio"
              :aria-checked="icon === nameOpt"
              :aria-label="APP_ICON_LABELS[nameOpt]"
              :title="APP_ICON_LABELS[nameOpt]"
              class="flex min-h-10 items-center justify-center rounded-xl border transition-colors pointer-coarse:min-h-11 pointer-coarse:min-w-11"
              :class="icon === nameOpt
                ? 'border-primary bg-primary/10 text-primary'
                : 'border-border bg-background text-muted-foreground hover:bg-muted hover:text-foreground'"
              :data-settings-icon="nameOpt"
              @click="icon = nameOpt"
            >
              <component :is="resolveAppIcon(nameOpt)" class="size-4" aria-hidden="true" />
            </button>
          </div>
        </div>

        <div class="flex flex-col gap-2">
          <span :id="scopeLabelId" class="text-sm font-medium">Who can see it</span>
          <div
            role="radiogroup"
            :aria-labelledby="scopeLabelId"
            class="grid grid-cols-3 gap-1.5 rounded-xl border border-border bg-muted/50 p-1"
          >
            <button
              v-for="opt in scopeOptions"
              :key="opt.value"
              type="button"
              role="radio"
              :aria-checked="scopeKind === opt.value"
              class="inline-flex min-h-9 items-center justify-center gap-1.5 rounded-lg px-2 py-1.5 text-xs font-medium transition-colors pointer-coarse:min-h-11 sm:text-sm"
              :class="scopeKind === opt.value
                ? 'bg-card text-foreground shadow-soft'
                : 'text-muted-foreground hover:text-foreground'"
              :data-settings-scope="opt.value"
              @click="scopeKind = opt.value"
            >
              <component :is="opt.icon" class="size-3.5 shrink-0" aria-hidden="true" />
              <span>{{ opt.label }}</span>
            </button>
          </div>

          <div v-if="scopeKind === 'Group'" class="mt-1 flex flex-col gap-2 rounded-xl border border-border bg-muted/30 p-3">
            <p v-if="groups.length === 0" class="text-sm text-muted-foreground">
              No groups are available to share with.
            </p>
            <label
              v-for="group in groups"
              :key="group.id"
              class="flex min-h-10 cursor-pointer items-center gap-2.5 rounded-lg border border-border bg-card px-3 py-2 text-sm pointer-coarse:min-h-11"
            >
              <Checkbox
                :model-value="groupIds.includes(group.id)"
                @update:model-value="(val) => toggleGroup(group.id, val)"
              />
              <span class="min-w-0 truncate font-medium">{{ group.name }}</span>
            </label>
          </div>

          <label
            v-if="scopeKind !== 'Personal'"
            :for="viewersCanEditId"
            class="mt-1 flex min-h-11 cursor-pointer items-start gap-2.5 rounded-xl border border-border bg-muted/30 p-3 text-sm"
          >
            <Checkbox
              :id="viewersCanEditId"
              class="mt-0.5"
              data-settings-viewers-can-edit
              :model-value="viewersCanEditData"
              @update:model-value="(val) => { viewersCanEditData = val === true }"
            />
            <span class="flex min-w-0 flex-col gap-0.5">
              <span class="font-medium text-foreground">Viewers can edit data</span>
              <span class="text-xs leading-relaxed text-muted-foreground">
                Let people who can open this app save state, upload files, and edit database rows. Database schema changes stay restricted to app managers.
              </span>
            </span>
          </label>
        </div>

        <p v-if="errorText" role="alert" class="rounded-lg border border-destructive/30 bg-destructive/10 px-3 py-2 text-sm text-destructive">
          {{ errorText }}
        </p>

        <DialogFooter class="gap-2 sm:justify-end">
          <Button type="button" variant="outline" class="min-h-10 pointer-coarse:min-h-11" :disabled="saving" @click="open = false">
            Cancel
          </Button>
          <Button type="submit" class="min-h-10 pointer-coarse:min-h-11" :disabled="!canSave" data-settings-save>
            {{ saving ? 'Saving…' : 'Save changes' }}
          </Button>
        </DialogFooter>
      </form>

      <div v-if="app && sortedVersions.length > 0" class="flex flex-col gap-2 border-t border-border pt-4">
        <div class="flex items-center gap-2 text-sm font-semibold">
          <History class="size-4 text-muted-foreground" aria-hidden="true" />
          <span>Version history</span>
        </div>
        <div class="flex max-h-48 flex-col gap-1.5 overflow-y-auto pr-1">
          <div
            v-for="ver in sortedVersions"
            :key="ver.version"
            class="flex items-center justify-between gap-2 rounded-xl border border-border bg-background px-3 py-2 text-xs"
          >
            <div class="min-w-0 flex-1">
              <div class="flex items-center gap-2">
                <span class="font-mono font-semibold tabular-nums">v{{ ver.version }}</span>
                <Badge v-if="ver.version === app.currentVersion" variant="secondary" class="px-1.5 py-0 text-[0.65rem]">
                  Current
                </Badge>
                <span class="text-muted-foreground">{{ formatBytes(ver.bundleBytes) }}</span>
              </div>
              <p class="mt-0.5 truncate text-muted-foreground">
                {{ shortWhen(ver.publishedAt) }}<template v-if="ver.changeNote"> · {{ ver.changeNote }}</template>
              </p>
            </div>
            <Button
              v-if="ver.version !== app.currentVersion"
              type="button"
              variant="outline"
              size="sm"
              class="shrink-0 pointer-coarse:min-h-11"
              :disabled="rollingBack"
              :data-rollback-version="ver.version"
              @click="emit('rollback', ver.version)"
            >
              Restore
            </Button>
          </div>
        </div>
      </div>

      <div v-if="app" class="flex flex-col gap-2 border-t border-border pt-4">
        <p v-if="app.sourceWorkspacePath" class="truncate font-mono text-[0.7rem] text-muted-foreground">
          Source: {{ app.sourceWorkspacePath }}
        </p>
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="text-xs text-muted-foreground">Remove this app and all saved data.</span>
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="border-destructive/40 text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
            data-settings-delete
            @click="deleteConfirmOpen = true"
          >
            <Trash2 class="mr-1.5 size-3.5" aria-hidden="true" />
            Delete app
          </Button>
        </div>
      </div>
    </DialogContent>
  </Dialog>

  <ConfirmDialog
    v-if="app"
    v-model:open="deleteConfirmOpen"
    variant="destructive"
    :busy="deleting"
    title="Delete app?"
    :description="`This permanently deletes ${app.name}, its saved data, and all stored versions. People who use it will lose access immediately.`"
    confirm-label="Delete app"
    confirming-label="Deleting…"
    confirm-test-id="confirm-delete-app"
    @confirm="handleConfirmDelete"
  />
</template>
