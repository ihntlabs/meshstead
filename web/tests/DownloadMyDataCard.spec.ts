import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import DownloadMyDataCard from '@/features/settings/components/DownloadMyDataCard.vue'
import { flush, queryPlugin, testQueryClient } from './helpers'

async function settle() {
  for (let i = 0; i < 3; i++) await flush()
}

describe('DownloadMyDataCard', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('explains included categories and explicitly states secrets and credentials are excluded', () => {
    const wrapper = mount(DownloadMyDataCard, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })

    const text = wrapper.text()
    expect(text).toContain('Your data')
    expect(text).toContain('passwords')
    expect(text).toContain('API keys')
    expect(text).toContain('OAuth tokens')
    expect(text).toContain('Vault secrets')
    expect(text).toContain('SQLite databases')
    expect(text).toContain('never included')
    expect(wrapper.get('[data-download-my-data]').text()).toContain('Download my data')
  })

  it('fetches /api/me/data-export, triggers anchor download with filename, and revokes the object URL after a delay', async () => {
    vi.useFakeTimers()
    try {
      const zipBlob = new Blob(['PK\x03\x04test'], { type: 'application/zip' })
      const fetchMock = vi.fn().mockResolvedValue(
        new Response(zipBlob, {
          status: 200,
          headers: {
            'Content-Type': 'application/zip',
            'Content-Disposition': 'attachment; filename="meshstead-my-data-2026-12-29.zip"',
          },
        }),
      )
      vi.stubGlobal('fetch', fetchMock)

      const createObjectUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:meshstead-export')
      const revokeObjectUrl = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
      const clickedAnchors: HTMLAnchorElement[] = []
      const origClick = HTMLAnchorElement.prototype.click
      vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
        clickedAnchors.push(this)
      })

      const wrapper = mount(DownloadMyDataCard, {
        global: { plugins: [queryPlugin(testQueryClient())] },
      })

      await wrapper.get('[data-download-my-data]').trigger('click')
      await settle()

      expect(fetchMock).toHaveBeenCalledWith('/api/me/data-export', {
        method: 'GET',
        credentials: 'same-origin',
      })
      expect(createObjectUrl).toHaveBeenCalledTimes(1)
      expect(clickedAnchors).toHaveLength(1)
      expect(clickedAnchors[0]!.href).toBe('blob:meshstead-export')
      expect(clickedAnchors[0]!.download).toBe('meshstead-my-data-2026-12-29.zip')
      expect(revokeObjectUrl).not.toHaveBeenCalled()
      vi.advanceTimersByTime(10_000)
      expect(revokeObjectUrl).toHaveBeenCalledWith('blob:meshstead-export')
      expect(toast.success).toHaveBeenCalledWith('Your data export is downloading.')
      expect(wrapper.find('[role="alert"]').exists()).toBe(false)

      HTMLAnchorElement.prototype.click = origClick
    } finally {
      vi.useRealTimers()
    }
  })

  it('displays an inline error alert on 429 rate limiting', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ title: 'Too many tries. Wait a minute.' }), {
        status: 429,
        headers: { 'Content-Type': 'application/problem+json' },
      }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(DownloadMyDataCard, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })

    await wrapper.get('[data-download-my-data]').trigger('click')
    await settle()

    const alert = wrapper.get('[role="alert"]')
    expect(alert.text()).toContain('Too many export requests')
  })

  it('displays an inline error alert with problem detail on 500 failure', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ title: 'Internal Server Error', detail: 'Export storage unavailable.' }), {
        status: 500,
        headers: { 'Content-Type': 'application/problem+json' },
      }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(DownloadMyDataCard, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })

    await wrapper.get('[data-download-my-data]').trigger('click')
    await settle()

    const alert = wrapper.get('[role="alert"]')
    expect(alert.text()).toContain('Export storage unavailable.')
  })
})
