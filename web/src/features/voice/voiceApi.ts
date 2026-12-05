import { ApiError, api } from '@/shared/api/client'

export type VoiceAdminView = {
  sttEnabled: boolean
  sttProvider: string | null
  sttModel: string | null
  ttsEnabled: boolean
  ttsProvider: string | null
  ttsModel: string | null
  ttsVoice: string | null
  maxAudioBytes: number
  updatedAt: string | null
}

export type PutVoicePayload = {
  sttEnabled: boolean
  sttProvider: string | null
  sttModel: string | null
  ttsEnabled: boolean
  ttsProvider: string | null
  ttsModel: string | null
  ttsVoice: string | null
  maxAudioBytes?: number | null
}

export type VoiceStatus = {
  sttEnabled: boolean
  ttsEnabled: boolean
  maxAudioBytes: number
}

export function getAdminVoice(): Promise<VoiceAdminView> {
  return api<VoiceAdminView>('/api/admin/voice')
}

export function saveAdminVoice(payload: PutVoicePayload): Promise<void> {
  return api<void>('/api/admin/voice', { method: 'PUT', body: payload })
}

export function getVoiceStatus(): Promise<VoiceStatus> {
  return api<VoiceStatus>('/api/voice/status')
}

async function throwResponseError(response: Response): Promise<never> {
  let message = response.statusText || `Request failed (${response.status})`
  let title: string | undefined
  try {
    const problem = (await response.json()) as { title?: string; detail?: string }
    title = problem.title
    message = problem.detail || problem.title || message
  } catch {
    // non-JSON response
  }
  throw new ApiError(response.status, message, title)
}

export async function transcribeAudio(audio: Blob, fileName = 'recording.webm'): Promise<{ text: string }> {
  const form = new FormData()
  form.append('file', audio, fileName)

  const response = await fetch('/api/voice/transcribe', {
    method: 'POST',
    credentials: 'include',
    body: form,
  })
  if (!response.ok) return throwResponseError(response)
  return (await response.json()) as { text: string }
}

export async function synthesizeSpeech(text: string, signal?: AbortSignal): Promise<Blob> {
  const response = await fetch('/api/voice/speak', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ text }),
    signal,
  })
  if (!response.ok) return throwResponseError(response)
  return await response.blob()
}
