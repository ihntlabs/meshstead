import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { getVoiceStatus, type VoiceStatus } from '@/features/voice/voiceApi'
import { keys } from '@/shared/query/keys'
import { getGifStatus, getPreviewConfig, listActivePreviews } from '../api'
import type { ActivePreview, GifStatus, PreviewConfig } from '../types'

const CONFIG_STALE_MS = 5 * 60_000

const DEFAULT_PREVIEW_CONFIG: PreviewConfig = { enabled: false, wildcard: false }
const DEFAULT_VOICE_STATUS: VoiceStatus = { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 }
const DEFAULT_GIF_STATUS: GifStatus = { enabled: false }
const EMPTY_PREVIEWS: ActivePreview[] = []

export function usePreviewConfigQuery() {
  const queryClient = useQueryClient()
  return useQuery(
    {
      queryKey: keys.chat.previewConfig(),
      queryFn: getPreviewConfig,
      staleTime: CONFIG_STALE_MS,
      placeholderData: DEFAULT_PREVIEW_CONFIG,
    },
    queryClient,
  )
}

export function useVoiceStatusQuery() {
  const queryClient = useQueryClient()
  return useQuery(
    {
      queryKey: keys.voice.status(),
      queryFn: getVoiceStatus,
      staleTime: CONFIG_STALE_MS,
      placeholderData: DEFAULT_VOICE_STATUS,
    },
    queryClient,
  )
}

export function useGifStatusQuery() {
  const queryClient = useQueryClient()
  return useQuery(
    {
      queryKey: keys.gifs.status(),
      queryFn: getGifStatus,
      staleTime: CONFIG_STALE_MS,
      placeholderData: DEFAULT_GIF_STATUS,
    },
    queryClient,
  )
}

export function useActivePreviewsQuery() {
  const queryClient = useQueryClient()
  return useQuery(
    {
      queryKey: keys.chat.activePreviews(),
      queryFn: listActivePreviews,
      refetchInterval: 30_000,
      placeholderData: EMPTY_PREVIEWS,
    },
    queryClient,
  )
}
