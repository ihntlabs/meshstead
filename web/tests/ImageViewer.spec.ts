import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { nextTick } from 'vue'
import ImageViewer from '@/features/chat/components/ImageViewer.vue'

afterEach(() => {
  document.body.innerHTML = ''
})

describe('ImageViewer', () => {
  it('the_viewer_without_new_props_is_unchanged', async () => {
    const w = mount(ImageViewer, {
      props: { open: false, src: 'https://x.example/p.png', alt: 'La Follette weather' },
      attachTo: document.body,
    })
    await w.setProps({ open: true })
    await nextTick()
    const dialog = document.querySelector('[role="dialog"]')
    expect(dialog).not.toBeNull()
    // The header is the alt text over the host line, as before.
    expect(dialog!.textContent).toContain('La Follette weather')
    expect(dialog!.textContent).toContain('From x.example')
    // And no Download where there is no downloadUrl.
    expect(dialog!.querySelector('[aria-label="Download"]')).toBeNull()
    const openTab = dialog!.querySelector('a[target="_blank"]')
    expect(openTab?.getAttribute('href')).toBe('https://x.example/p.png')
    w.unmount()
  })
})
