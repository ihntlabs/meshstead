import { api } from '@/shared/api/client'
import type {
  AssignCardInput,
  BoardDetail,
  BoardListResponse,
  BoardSummary,
  BoardWorkflowSettings,
  CreateBoardInput,
  CreateCardInput,
  MoveCardInput,
  UpdateBoardSettingsInput,
  UpdateCardInput,
  WorkCard,
} from './types'

const boardUrl = (boardId: string) => `/api/boards/${encodeURIComponent(boardId)}`
const cardUrl = (boardId: string, cardId: string) => `${boardUrl(boardId)}/cards/${encodeURIComponent(cardId)}`

export const listBoards = () => api<BoardListResponse>('/api/boards')

export const createBoard = (input: CreateBoardInput) =>
  api<{ board: BoardSummary }>('/api/boards', { method: 'POST', body: input })

export const getBoard = (boardId: string) => api<BoardDetail>(boardUrl(boardId))

export const archiveBoard = (boardId: string) => api(boardUrl(boardId), { method: 'DELETE' })

export const createCard = (boardId: string, input: CreateCardInput) =>
  api<{ card: WorkCard }>(`${boardUrl(boardId)}/cards`, { method: 'POST', body: input })

export const updateCard = (boardId: string, cardId: string, input: UpdateCardInput) =>
  api<WorkCard>(cardUrl(boardId, cardId), { method: 'PUT', body: input })

export const moveCard = (boardId: string, cardId: string, input: MoveCardInput) =>
  api<WorkCard>(`${cardUrl(boardId, cardId)}/move`, { method: 'POST', body: input })

export const assignCard = (boardId: string, cardId: string, input: AssignCardInput) =>
  api<WorkCard>(`${cardUrl(boardId, cardId)}/assignee`, { method: 'PUT', body: input })

export const commentCard = (boardId: string, cardId: string, body: string, notifyAssignee = true) =>
  api<WorkCard>(`${cardUrl(boardId, cardId)}/comments`, { method: 'POST', body: { body, notifyAssignee } })

export const deleteCard = (boardId: string, cardId: string) => api(cardUrl(boardId, cardId), { method: 'DELETE' })

export const updateBoardSettings = (boardId: string, input: UpdateBoardSettingsInput) =>
  api<BoardWorkflowSettings>(`${boardUrl(boardId)}/settings`, { method: 'PUT', body: input })

export const dispatchCard = (boardId: string, cardId: string) =>
  api<WorkCard>(`${cardUrl(boardId, cardId)}/dispatch`, { method: 'POST' })
