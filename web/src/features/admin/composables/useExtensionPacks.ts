import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import type { VettingReportView } from '@/shared/types/vetting'
import {
  deleteExtensionPack,
  installExtensionPackJson,
  installExtensionPackZip,
  listExtensionPackCatalog,
  listExtensionPacks,
  previewExtensionPackJson,
  previewExtensionPackZip,
  setExtensionPackEnabled,
  vetExtensionPackJson,
  vetExtensionPackZip,
  type ExtensionPackInstallOptions,
  type ExtensionPackPreviewView,
  type ExtensionPackView,
} from '../extensionPacksApi'

export type InstallSourceMode = 'catalog' | 'zip' | 'json'

export function useExtensionPacks() {
  const queryClient = useQueryClient()

  const packsQuery = useQuery({ queryKey: keys.extensionPacks.all(), queryFn: listExtensionPacks })
  const catalogQuery = useQuery({ queryKey: keys.extensionPacks.catalog(), queryFn: listExtensionPackCatalog })

  const packs = computed(() => packsQuery.data.value ?? [])
  const catalog = computed(() => catalogQuery.data.value ?? [])

  const installOpen = ref(false)
  const sourceMode = ref<InstallSourceMode>('catalog')
  const selectedFile = shallowRef<File | null>(null)
  const manifestJson = ref('')
  const preview = shallowRef<ExtensionPackPreviewView | null>(null)
  const vetReport = shallowRef<VettingReportView | null>(null)
  const vetError = shallowRef<string | null>(null)
  const confirmRemove = shallowRef<ExtensionPackView | null>(null)
  const removeSkillsOnDelete = ref(true)
  const actionError = ref<string | null>(null)

  function resetVet() {
    vetReport.value = null
    vetError.value = null
  }

  function invalidateAll() {
    return Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.extensionPacks.root() }),
      queryClient.invalidateQueries({ queryKey: keys.mcp.root() }),
      queryClient.invalidateQueries({ queryKey: keys.tools.root() }),
      queryClient.invalidateQueries({ queryKey: keys.skills.root() }),
      queryClient.invalidateQueries({ queryKey: keys.connections.root() }),
      queryClient.invalidateQueries({ queryKey: keys.network.root() }),
    ])
  }

  const previewMutation = useMutation({
    mutationFn: async (input: { file?: File; catalogSlug?: string; manifestJson?: string }) => {
      if (input.file) return previewExtensionPackZip(input.file)
      return previewExtensionPackJson({ catalogSlug: input.catalogSlug, manifestJson: input.manifestJson })
    },
    onSuccess: (res) => {
      preview.value = res
      resetVet()
      actionError.value = null
    },
    onError: (err) => {
      actionError.value = err instanceof ApiError ? err.message : 'Could not inspect extension pack.'
    },
  })

  const vetMutation = useMutation({
    mutationFn: async (input: { file?: File; catalogSlug?: string; manifestJson?: string; dryRun?: boolean }) => {
      const dryRun = input.dryRun ?? true
      if (input.file) return vetExtensionPackZip(input.file, dryRun)
      return vetExtensionPackJson({ catalogSlug: input.catalogSlug, manifestJson: input.manifestJson, dryRun })
    },
    onMutate: () => {
      vetError.value = null
    },
    onSuccess: (res) => {
      vetReport.value = res
      vetError.value = null
    },
    onError: (err) => {
      vetError.value = err instanceof ApiError ? err.message : 'Sandboxed dry-run failed.'
    },
  })

  const installMutation = useMutation({
    mutationFn: async (payload: { file?: File | null; options: ExtensionPackInstallOptions }) => {
      if (payload.file) return installExtensionPackZip(payload.file, payload.options)
      return installExtensionPackJson(payload.options)
    },
    onSuccess: async (installed) => {
      await invalidateAll()
      installOpen.value = false
      preview.value = null
      resetVet()
      selectedFile.value = null
      manifestJson.value = ''
      actionError.value = null
      toast.success(`Installed ${installed.name}.`)
    },
    onError: (err) => {
      actionError.value = err instanceof ApiError ? err.message : 'Could not install extension pack.'
    },
  })

  const toggleMutation = useMutation({
    mutationFn: ({ slug, enabled }: { slug: string; enabled: boolean }) => setExtensionPackEnabled(slug, enabled),
    onSuccess: async (updated) => {
      await invalidateAll()
      toast.success(`${updated.name} ${updated.enabled ? 'enabled' : 'disabled'}.`)
    },
    onError: (err) => {
      toast.error(err instanceof ApiError ? err.message : 'Could not update extension pack.')
    },
  })

  const removeMutation = useMutation({
    mutationFn: ({ slug, removeSkills }: { slug: string; removeSkills: boolean }) =>
      deleteExtensionPack(slug, removeSkills),
    onSuccess: async () => {
      confirmRemove.value = null
      await invalidateAll()
      toast.success('Extension pack removed.')
    },
    onError: (err) => {
      confirmRemove.value = null
      toast.error(err instanceof ApiError ? err.message : 'Could not remove extension pack.')
    },
  })

  function openInstall(mode: InstallSourceMode = 'catalog') {
    sourceMode.value = mode
    preview.value = null
    resetVet()
    selectedFile.value = null
    manifestJson.value = ''
    actionError.value = null
    installOpen.value = true
  }

  return {
    packs,
    catalog,
    packsPending: computed(() => packsQuery.isPending.value),
    packsLoadError: computed(() =>
      packsQuery.error.value
        ? (packsQuery.error.value instanceof ApiError ? packsQuery.error.value.message : 'Could not load extension packs.')
        : null,
    ),
    catalogPending: computed(() => catalogQuery.isPending.value),
    installOpen,
    sourceMode,
    selectedFile,
    manifestJson,
    preview,
    vetReport,
    vetError,
    confirmRemove,
    removeSkillsOnDelete,
    actionError,
    isPreviewing: computed(() => previewMutation.isPending.value),
    isVetting: computed(() => vetMutation.isPending.value),
    isInstalling: computed(() => installMutation.isPending.value),
    isToggling: computed(() => toggleMutation.isPending.value),
    isRemoving: computed(() => removeMutation.isPending.value),
    openInstall,
    resetVet,
    runPreview: previewMutation.mutate,
    runVet: vetMutation.mutate,
    runInstall: installMutation.mutate,
    runToggle: toggleMutation.mutate,
    runRemove: removeMutation.mutate,
  }
}
