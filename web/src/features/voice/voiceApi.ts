import { ApiError, api } from '@/shared/api/client'

export type VoiceSttKind = 'browser' | 'provider' | 'openai-custom' | 'elevenlabs'
export type VoiceProviderKind = VoiceSttKind | 'edge'

export type VoiceAdminView = {
  sttEnabled: boolean
  sttKind: VoiceSttKind
  sttProvider: string | null
  sttBaseUrl: string | null
  sttKeySet: boolean
  sttKeyLast4: string | null
  sttModel: string | null
  ttsEnabled: boolean
  ttsKind: VoiceProviderKind
  ttsProvider: string | null
  ttsBaseUrl: string | null
  ttsKeySet: boolean
  ttsKeyLast4: string | null
  ttsModel: string | null
  ttsVoice: string | null
  maxAudioBytes: number
  usingEnvDefaults: boolean
  updatedAt: string | null
}

export type PutVoicePayload = {
  sttEnabled: boolean
  sttKind: VoiceSttKind
  sttProvider: string | null
  sttBaseUrl: string | null
  sttApiKey?: string | null
  sttModel: string | null
  ttsEnabled: boolean
  ttsKind: VoiceProviderKind
  ttsProvider: string | null
  ttsBaseUrl: string | null
  ttsApiKey?: string | null
  ttsModel: string | null
  ttsVoice: string | null
  maxAudioBytes?: number | null
}

export type VoiceTestPayload = {
  mode: 'stt' | 'tts'
  kind: VoiceProviderKind
  provider?: string | null
  baseUrl?: string | null
  apiKey?: string | null
  model?: string | null
  voice?: string | null
}

export type VoiceTestView = {
  ok: boolean
  statusCode: number | null
  latencyMs: number
  audioBytes: number | null
  error: string | null
}

export type VoiceStatus = {
  sttEnabled: boolean
  ttsEnabled: boolean
  maxAudioBytes: number
  sttKind?: VoiceSttKind
}

export function getAdminVoice(): Promise<VoiceAdminView> {
  return api<VoiceAdminView>('/api/admin/voice')
}

export function saveAdminVoice(payload: PutVoicePayload): Promise<void> {
  return api<void>('/api/admin/voice', { method: 'PUT', body: payload })
}

export function testAdminVoice(payload: VoiceTestPayload): Promise<VoiceTestView> {
  return api<VoiceTestView>('/api/admin/voice/test', { method: 'POST', body: payload })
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

export async function synthesizeSpeech(
  text: string,
  signal?: AbortSignal,
  options?: { agentId?: string | null; voice?: string | null },
): Promise<Blob> {
  const response = await fetch('/api/voice/speak', {
    method: 'POST',
    credentials: 'include',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      text,
      ...(options?.agentId ? { agentId: options.agentId } : {}),
      ...(options?.voice ? { voice: options.voice } : {}),
    }),
    signal,
  })
  if (!response.ok) return throwResponseError(response)
  return await response.blob()
}
