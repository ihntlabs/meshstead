import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import {
  addSharedListItem,
  clearCompletedListItems,
  createSharedList,
  deleteSharedList,
  deleteSharedListItem,
  getSharedList,
  listSharedLists,
  renameSharedList,
  type SharedListDetail,
  updateSharedListItem,
} from '../api'

export function useLists() {
  const route = useRoute()
  const router = useRouter()
  const chat = useChat()
  const queryClient = useQueryClient()

  const selectedListId = ref<string | null>(typeof route.params.listId === 'string' ? route.params.listId : null)
  const roomFilter = computed(() => (typeof route.query.roomId === 'string' ? route.query.roomId : null))
  const scopeFilter = computed(() => (route.query.scope === 'person' ? 'person' : null))

  watch(
    () => route.params.listId,
    (id) => {
      selectedListId.value = typeof id === 'string' ? id : null
    },
  )

  const listsQuery = useQuery({
    queryKey: computed(() => keys.lists.all(roomFilter.value)),
    queryFn: () => listSharedLists(roomFilter.value),
    refetchInterval: 30_000,
  })

  const filteredLists = computed(() => {
    const all = listsQuery.data.value ?? []
    if (scopeFilter.value === 'person') return all.filter((l) => l.scopeKind === 'person')
    return all
  })

  const personalLists = computed(() => filteredLists.value.filter((l) => l.scopeKind === 'person'))
  const roomLists = computed(() => filteredLists.value.filter((l) => l.scopeKind === 'room'))

  const sharedRooms = computed(() =>
    chat.activeRooms.filter((r) => r.kind === 'Shared' && !r.archivedAt),
  )

  watch(
    [filteredLists, selectedListId],
    ([lists, current]) => {
      if (lists.length === 0) return
      if (current && lists.some((l) => l.id === current)) return
      if (!current && typeof window !== 'undefined' && window.innerWidth >= 768) {
        selectedListId.value = lists[0].id
        void router.replace({ path: `/lists/${lists[0].id}`, query: route.query })
      }
    },
    { immediate: true },
  )

  const detailQuery = useQuery({
    queryKey: computed(() => keys.lists.detail(selectedListId.value ?? '')),
    queryFn: () => getSharedList(selectedListId.value!),
    enabled: computed(() => !!selectedListId.value),
    refetchInterval: 15_000,
  })

  function selectList(id: string) {
    selectedListId.value = id
    void router.push({ path: `/lists/${id}`, query: route.query })
  }

  function clearSelection() {
    selectedListId.value = null
    void router.push({ path: '/lists', query: route.query })
  }

  function clearFilter() {
    void router.push({ path: selectedListId.value ? `/lists/${selectedListId.value}` : '/lists', query: {} })
  }

  function syncDetail(detail: SharedListDetail) {
    queryClient.setQueryData(keys.lists.detail(detail.id), detail)
    void queryClient.invalidateQueries({ queryKey: keys.lists.all(roomFilter.value) })
  }

  const createMutation = useMutation({
    mutationFn: createSharedList,
    onSuccess: async ({ list }) => {
      toast.success(`Created list "${list.name}".`)
      await queryClient.invalidateQueries({ queryKey: keys.lists.root() })
      queryClient.setQueryData(keys.lists.detail(list.id), list)
      selectList(list.id)
    },
  })

  const renameMutation = useMutation({
    mutationFn: ({ id, name }: { id: string; name: string }) => renameSharedList(id, name),
    onSuccess: (detail) => {
      toast.success(`Renamed list to "${detail.name}".`)
      syncDetail(detail)
    },
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => deleteSharedList(id),
    onSuccess: async (_res, id) => {
      toast.success('Deleted list.')
      queryClient.removeQueries({ queryKey: keys.lists.detail(id) })
      await queryClient.invalidateQueries({ queryKey: keys.lists.root() })
      if (selectedListId.value === id) clearSelection()
    },
  })

  const addItemMutation = useMutation({
    mutationFn: ({ listId, text }: { listId: string; text: string }) => addSharedListItem(listId, text),
    onSuccess: syncDetail,
  })

  const updateItemMutation = useMutation({
    mutationFn: ({ listId, itemId, input }: { listId: string; itemId: string; input: { text?: string; done?: boolean } }) =>
      updateSharedListItem(listId, itemId, input),
    onSuccess: syncDetail,
  })

  const deleteItemMutation = useMutation({
    mutationFn: ({ listId, itemId }: { listId: string; itemId: string }) => deleteSharedListItem(listId, itemId),
    onSuccess: syncDetail,
  })

  const clearCompletedMutation = useMutation({
    mutationFn: (listId: string) => clearCompletedListItems(listId),
    onSuccess: (detail) => {
      toast.success('Cleared completed items.')
      syncDetail(detail)
    },
  })

  return {
    listsQuery,
    detailQuery,
    filteredLists,
    personalLists,
    roomLists,
    sharedRooms,
    selectedListId,
    roomFilter,
    scopeFilter,
    selectList,
    clearSelection,
    clearFilter,
    createMutation,
    renameMutation,
    deleteMutation,
    addItemMutation,
    updateItemMutation,
    deleteItemMutation,
    clearCompletedMutation,
  }
}
