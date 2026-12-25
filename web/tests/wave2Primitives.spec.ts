import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import { describe, expect, it } from 'vitest'
import PageTabs, { type PageTab } from '@/shared/ui/PageTabs.vue'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'

describe('SecretInput', () => {
  it('masks by default, toggles reveal state with accessible labels, and defaults hygiene attributes', async () => {
    const wrapper = mount(SecretInput, {
      props: {
        modelValue: 'top-secret',
      },
      attrs: {
        id: 'api-key',
        name: 'apiKey',
        autocomplete: 'new-password',
        placeholder: 'Paste API key',
        'data-test': 'secret-field',
      },
    })

    const input = wrapper.get('#api-key')
    const toggle = wrapper.get('[data-secret-toggle]')

    expect(input.element.tagName).toBe('INPUT')
    expect(input.attributes('type')).toBe('password')
    expect(input.attributes('name')).toBe('apiKey')
    expect(input.attributes('autocomplete')).toBe('new-password')
    expect(input.attributes('placeholder')).toBe('Paste API key')
    expect(input.attributes('data-test')).toBe('secret-field')
    expect(input.attributes('autocorrect')).toBe('off')
    expect(input.attributes('autocapitalize')).toBe('none')
    expect(input.attributes('spellcheck')).toBe('false')
    expect(toggle.attributes('aria-pressed')).toBe('false')
    expect(toggle.attributes('aria-label')).toBe('Show secret')

    await toggle.trigger('click')
    expect(input.attributes('type')).toBe('text')
    expect(toggle.attributes('aria-pressed')).toBe('true')
    expect(toggle.attributes('aria-label')).toBe('Hide secret')

    await toggle.trigger('click')
    expect(input.attributes('type')).toBe('password')
    expect(toggle.attributes('aria-pressed')).toBe('false')
    expect(toggle.attributes('aria-label')).toBe('Show secret')
  })

  it('supports v-model updates via .setValue() on the forwarded id, custom labels, disabled state, and attribute overrides', async () => {
    const token = ref('')
    const wrapper = mount({
      components: { SecretInput },
      setup: () => ({ token }),
      template: `
        <SecretInput
          id="secret-id"
          v-model="token"
          show-label="Reveal token"
          hide-label="Mask token"
          wrapper-class="max-w-sm"
          class="font-mono"
          spellcheck="true"
        />
      `,
    })
    const input = wrapper.get('#secret-id')
    const toggle = wrapper.get('[data-secret-toggle]')

    expect(wrapper.element.classList.contains('max-w-sm')).toBe(true)
    expect(input.classes()).toContain('font-mono')
    expect(input.classes()).toContain('pr-10')
    expect(input.attributes('spellcheck')).toBe('true')
    expect(toggle.attributes('aria-label')).toBe('Reveal token')

    await input.setValue('abc123')
    expect(token.value).toBe('abc123')

    await toggle.trigger('click')
    expect(toggle.attributes('aria-label')).toBe('Mask token')

    const disabledWrapper = mount(SecretInput, {
      props: { modelValue: 'locked', disabled: true },
      attrs: { id: 'locked-secret' },
    })
    expect(disabledWrapper.get('#locked-secret').attributes('disabled')).toBeDefined()
    expect(disabledWrapper.get('#locked-secret').attributes('autocomplete')).toBe('new-password')
    expect(disabledWrapper.get('[data-secret-toggle]').attributes('disabled')).toBeDefined()
    await disabledWrapper.get('[data-secret-toggle]').trigger('click')
    expect(disabledWrapper.get('#locked-secret').attributes('type')).toBe('password')

    const loginWrapper = mount(SecretInput, {
      props: { modelValue: '' },
      attrs: { id: 'login-secret', autocomplete: 'current-password' },
    })
    expect(loginWrapper.get('#login-secret').attributes('autocomplete')).toBe('current-password')
  })
})

describe('RadioGroup', () => {
  it('renders radiogroup semantics, reflects initial selection, and updates v-model on item click', async () => {
    const mode = ref('tls')
    const wrapper = mount({
      components: { RadioGroup, RadioGroupItem },
      setup: () => ({ mode }),
      template: `
        <RadioGroup v-model="mode" aria-label="Transport security">
          <label class="flex items-center gap-2">
            <RadioGroupItem id="opt-tls" value="tls" />
            <span>TLS</span>
          </label>
          <label class="flex items-center gap-2">
            <RadioGroupItem id="opt-starttls" value="starttls" />
            <span>STARTTLS</span>
          </label>
          <label class="flex items-center gap-2">
            <RadioGroupItem id="opt-none" value="none" disabled />
            <span>None</span>
          </label>
        </RadioGroup>
      `,
    })
    const group = wrapper.get('[role="radiogroup"]')
    const tls = wrapper.get('#opt-tls')
    const starttls = wrapper.get('#opt-starttls')
    const none = wrapper.get('#opt-none')

    expect(group.attributes('aria-label')).toBe('Transport security')
    expect(tls.attributes('role')).toBe('radio')
    expect(tls.attributes('aria-checked')).toBe('true')
    expect(tls.attributes('data-state')).toBe('checked')
    expect(tls.find('[data-slot="radio-group-indicator"]').exists()).toBe(true)
    expect(starttls.attributes('aria-checked')).toBe('false')
    expect(starttls.attributes('data-state')).toBe('unchecked')

    await starttls.trigger('click')
    expect(mode.value).toBe('starttls')
    expect(starttls.attributes('aria-checked')).toBe('true')
    expect(starttls.attributes('data-state')).toBe('checked')
    expect(tls.attributes('aria-checked')).toBe('false')

    await none.trigger('click')
    expect(mode.value).toBe('starttls')
    expect(none.attributes('aria-checked')).toBe('false')
  })
})

describe('PageTabs', () => {
  it('supports ArrowLeft, ArrowRight, Home, and End keyboard navigation with roving tabindex and focus movement', async () => {
    const tabs: PageTab[] = [
      { id: 'general', label: 'General' },
      { id: 'security', label: 'Security', badge: 3 },
      { id: 'billing', label: 'Billing', badge: 'New' },
    ]

    const active = ref('general')
    const wrapper = mount({
      components: { PageTabs },
      setup: () => ({ active, tabs }),
      template: `<PageTabs v-model="active" :tabs="tabs" label="Settings sections" />`,
    }, { attachTo: document.body })

    try {
      const general = wrapper.get('[data-tab="general"]')
      const security = wrapper.get('[data-tab="security"]')
      const billing = wrapper.get('[data-tab="billing"]')

      expect(general.attributes('tabindex')).toBe('0')
      expect(general.attributes('aria-selected')).toBe('true')
      expect(security.attributes('tabindex')).toBe('-1')
      expect(billing.attributes('tabindex')).toBe('-1')

      ;(general.element as HTMLButtonElement).focus()
      await general.trigger('keydown', { key: 'ArrowRight' })
      expect(active.value).toBe('security')
      expect(document.activeElement).toBe(security.element)
      expect(security.attributes('tabindex')).toBe('0')
      expect(general.attributes('tabindex')).toBe('-1')

      await security.trigger('keydown', { key: 'End' })
      expect(active.value).toBe('billing')
      expect(document.activeElement).toBe(billing.element)
      expect(billing.attributes('tabindex')).toBe('0')

      await billing.trigger('keydown', { key: 'ArrowRight' })
      expect(active.value).toBe('general')
      expect(document.activeElement).toBe(general.element)

      await general.trigger('keydown', { key: 'ArrowLeft' })
      expect(active.value).toBe('billing')
      expect(document.activeElement).toBe(billing.element)

      await billing.trigger('keydown', { key: 'Home' })
      expect(active.value).toBe('general')
      expect(document.activeElement).toBe(general.element)
    } finally {
      wrapper.unmount()
    }
  })

  it('renders optional pill badges only when truthy/non-zero', () => {
    const tabs: PageTab[] = [
      { id: 'none', label: 'Plain' },
      { id: 'zero', label: 'Zero', badge: 0 },
      { id: 'empty', label: 'Empty', badge: '' },
      { id: 'count', label: 'Alerts', badge: 5 },
      { id: 'tag', label: 'Beta', badge: 'New' },
    ]

    const wrapper = mount(PageTabs, {
      props: {
        modelValue: 'count',
        tabs,
      },
    })

    expect(wrapper.get('[data-tab="none"]').find('[data-tab-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-tab="zero"]').find('[data-tab-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-tab="empty"]').find('[data-tab-badge]').exists()).toBe(false)
    expect(wrapper.get('[data-tab="count"]').get('[data-tab-badge]').text()).toBe('5')
    expect(wrapper.get('[data-tab="tag"]').get('[data-tab-badge]').text()).toBe('New')
  })
})
