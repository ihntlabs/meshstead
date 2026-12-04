import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { getActivePinia } from 'pinia'
import { computed, onScopeDispose, shallowRef, watch, type Ref } from 'vue'
import { useChat } from '@/features/chat/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import {
  archiveBoard,
  assignCard,
  commentCard,
  createBoard,
  createCard,
  deleteCard,
  dispatchCard,
  getBoard,
  listBoards,
  moveCard,
  updateBoardSettings,
  updateCard,
} from '../api'
import {
  CARD_COLUMNS,
  type AssignCardInput,
  type CardColumn,
  type CardPriority,
  type CreateBoardInput,
  type CreateCardInput,
  type MoveCardInput,
  type UpdateBoardSettingsInput,
  type UpdateCardInput,
  type WorkCard,
} from '../types'

export function useBoards(routeBoardId?: Ref<string | undefined>) {
  const queryClient = useQueryClient()

  if (getActivePinia()) {
    const chat = useChat()
    const unsubscribe = chat.onBoardChanged((event) => {
      void queryClient.invalidateQueries({ queryKey: keys.boards.list() })
      if (event?.boardId) {
        void queryClient.invalidateQueries({ queryKey: keys.boards.detail(event.boardId) })
      } else {
        void queryClient.invalidateQueries({ queryKey: keys.boards.root() })
      }
    })
    onScopeDispose(unsubscribe)
  }

  const boardsQuery = useQuery({
    queryKey: keys.boards.list(),
    queryFn: listBoards,
    refetchInterval: 30_000,
  })

  const boards = computed(() => boardsQuery.data.value?.boards ?? [])
  const assignees = computed(() => detailQuery.data.value?.assignees ?? boardsQuery.data.value?.assignees ?? [])
  const sharedRooms = computed(() => boardsQuery.data.value?.sharedRooms ?? [])

  const selectedBoardId = shallowRef<string>('')

  watch(
    [boards, () => routeBoardId?.value],
    ([list, fromRoute]) => {
      if (fromRoute && list.some((b) => b.id === fromRoute)) {
        selectedBoardId.value = fromRoute
        return
      }
      if (!selectedBoardId.value || !list.some((b) => b.id === selectedBoardId.value)) {
        selectedBoardId.value = list[0]?.id ?? ''
      }
    },
    { immediate: true },
  )

  const detailQuery = useQuery({
    queryKey: computed(() => keys.boards.detail(selectedBoardId.value || 'none')),
    queryFn: () => getBoard(selectedBoardId.value),
    enabled: computed(() => Boolean(selectedBoardId.value)),
    refetchInterval: 15_000,
  })

  const searchQuery = shallowRef('')
  const assigneeFilter = shallowRef<string>('all')
  const priorityFilter = shallowRef<CardPriority | 'all'>('all')

  const filteredCards = computed(() => {
    const cards = detailQuery.data.value?.cards ?? []
    const q = searchQuery.value.trim().toLowerCase()
    const af = assigneeFilter.value
    const pf = priorityFilter.value

    return cards.filter((c) => {
      if (pf !== 'all' && c.priority !== pf) return false
      if (af === 'unassigned' && c.assignee !== null) return false
      if (af !== 'all' && af !== 'unassigned' && c.assignee?.id !== af) return false
      if (q) {
        const matchesText =
          c.title.toLowerCase().includes(q) ||
          c.description.toLowerCase().includes(q) ||
          `#${c.number}`.includes(q) ||
          c.labels.some((l) => l.toLowerCase().includes(q))
        if (!matchesText) return false
      }
      return true
    })
  })

  const cardsByColumn = computed(() => {
    const grouped: Record<CardColumn, WorkCard[]> = {
      Backlog: [],
      Ready: [],
      InProgress: [],
      InReview: [],
      Blocked: [],
      Done: [],
    }
    for (const card of filteredCards.value) {
      grouped[card.column]?.push(card)
    }
    for (const col of CARD_COLUMNS) {
      grouped[col.id].sort((a, b) => a.position - b.position || a.number - b.number)
    }
    return grouped
  })

  async function refreshAll() {
    await queryClient.invalidateQueries({ queryKey: keys.boards.root() })
  }

  const createBoardMutation = useMutation({
    mutationFn: (input: CreateBoardInput) => createBoard(input),
    onSuccess: async ({ board }) => {
      selectedBoardId.value = board.id
      await refreshAll()
    },
  })

  const archiveBoardMutation = useMutation({
    mutationFn: (boardId: string) => archiveBoard(boardId),
    onSuccess: async () => {
      selectedBoardId.value = ''
      await refreshAll()
    },
  })

  const createCardMutation = useMutation({
    mutationFn: ({ boardId, input }: { boardId: string; input: CreateCardInput }) => createCard(boardId, input),
    onSuccess: refreshAll,
  })

  const updateCardMutation = useMutation({
    mutationFn: ({ boardId, cardId, input }: { boardId: string; cardId: string; input: UpdateCardInput }) =>
      updateCard(boardId, cardId, input),
    onSuccess: refreshAll,
  })

  const moveCardMutation = useMutation({
    mutationFn: ({ boardId, cardId, input }: { boardId: string; cardId: string; input: MoveCardInput }) =>
      moveCard(boardId, cardId, input),
    onSuccess: refreshAll,
  })

  const assignCardMutation = useMutation({
    mutationFn: ({ boardId, cardId, input }: { boardId: string; cardId: string; input: AssignCardInput }) =>
      assignCard(boardId, cardId, input),
    onSuccess: refreshAll,
  })

  const commentCardMutation = useMutation({
    mutationFn: ({ boardId, cardId, body, notifyAssignee = true }: { boardId: string; cardId: string; body: string; notifyAssignee?: boolean }) =>
      commentCard(boardId, cardId, body, notifyAssignee),
    onSuccess: refreshAll,
  })

  const deleteCardMutation = useMutation({
    mutationFn: ({ boardId, cardId }: { boardId: string; cardId: string }) => deleteCard(boardId, cardId),
    onSuccess: refreshAll,
  })

  const updateBoardSettingsMutation = useMutation({
    mutationFn: ({ boardId, input }: { boardId: string; input: UpdateBoardSettingsInput }) =>
      updateBoardSettings(boardId, input),
    onSuccess: refreshAll,
  })

  const dispatchCardMutation = useMutation({
    mutationFn: ({ boardId, cardId }: { boardId: string; cardId: string }) => dispatchCard(boardId, cardId),
    onSuccess: refreshAll,
  })

  const busy = computed(
    () =>
      createBoardMutation.isPending.value ||
      archiveBoardMutation.isPending.value ||
      createCardMutation.isPending.value ||
      updateCardMutation.isPending.value ||
      moveCardMutation.isPending.value ||
      assignCardMutation.isPending.value ||
      commentCardMutation.isPending.value ||
      deleteCardMutation.isPending.value ||
      updateBoardSettingsMutation.isPending.value ||
      dispatchCardMutation.isPending.value,
  )

  const errorMessage = computed(() => {
    const errs = [
      boardsQuery.error.value,
      detailQuery.error.value,
      createBoardMutation.error.value,
      archiveBoardMutation.error.value,
      createCardMutation.error.value,
      updateCardMutation.error.value,
      moveCardMutation.error.value,
      assignCardMutation.error.value,
      commentCardMutation.error.value,
      deleteCardMutation.error.value,
      updateBoardSettingsMutation.error.value,
      dispatchCardMutation.error.value,
    ]
    const first = errs.find(Boolean)
    if (!first) return null
    return first instanceof ApiError ? first.message : 'Could not complete board operation.'
  })

  return {
    boards,
    assignees,
    sharedRooms,
    selectedBoardId,
    boardsQuery,
    detailQuery,
    searchQuery,
    assigneeFilter,
    priorityFilter,
    filteredCards,
    cardsByColumn,
    busy,
    errorMessage,
    createBoardMutation,
    archiveBoardMutation,
    createCardMutation,
    updateCardMutation,
    moveCardMutation,
    assignCardMutation,
    commentCardMutation,
    deleteCardMutation,
    updateBoardSettingsMutation,
    dispatchCardMutation,
  }
}
