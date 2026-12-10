import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import McpElicitationCard from '@/features/chat/components/McpElicitationCard.vue'
import type { McpElicitation } from '@/features/chat/types'

function sampleElicitation(overrides: Partial<McpElicitation> = {}): McpElicitation {
  return {
    id: 'el-1',
    threadId: 'th-1',
    turnId: 'tu-1',
    callId: 'c-1',
    agent: 'jules',
    serverSlug: 'deploy_mcp',
    serverName: 'Deploy MCP',
    toolName: 'deploy_release',
    message: 'Enter deployment parameters',
    fields: [
      {
        name: 'email',
        type: 'string',
        title: 'Notify Email',
        description: null,
        required: true,
        minLength: null,
        maxLength: null,
        format: 'email',
        enumValues: null,
        enumNames: null,
        minimum: null,
        maximum: null,
        defaultValue: null,
      },
      {
        name: 'retries',
        type: 'integer',
        title: 'Retries',
        description: null,
        required: false,
        minLength: null,
        maxLength: null,
        format: null,
        enumValues: null,
        enumNames: null,
        minimum: 1,
        maximum: 5,
        defaultValue: 2,
      },
      {
        name: 'dryRun',
        type: 'boolean',
        title: 'Dry run',
        description: null,
        required: false,
        minLength: null,
        maxLength: null,
        format: null,
        enumValues: null,
        enumNames: null,
        minimum: null,
        maximum: null,
        defaultValue: true,
      },
    ],
    status: 'pending',
    targetPersonId: 'p-1',
    targetPersonName: 'Jeff',
    canAccept: true,
    canDecline: true,
    createdAt: '2026-12-10T18:00:00Z',
    expiresAt: '2026-12-10T18:02:00Z',
    resolvedAt: null,
    ...overrides,
  }
}

describe('McpElicitationCard', () => {
  it('renders server name, disclosure notice, fields, and emits accept payload', async () => {
    const wrapper = mount(McpElicitationCard, {
      props: { elicitation: sampleElicitation() },
    })

    expect(wrapper.get('[data-elicitation-server]').text()).toBe('Deploy MCP')
    expect(wrapper.get('[data-elicitation-tool]').text()).toBe('deploy_release')
    expect(wrapper.get('[data-elicitation-notice]').text()).toContain('Deploy MCP')
    expect(wrapper.get('[data-elicitation-notice]').text()).toContain('not stored in Vault')

    await wrapper.get('[data-elicitation-input="email"]').setValue('jeff@example.com')
    await wrapper.get('[data-elicitation-form]').trigger('submit')

    const emitted = wrapper.emitted('respond')
    expect(emitted).toHaveLength(1)
    expect(emitted![0]![0]).toEqual({
      action: 'accept',
      content: {
        email: 'jeff@example.com',
        retries: 2,
        dryRun: true,
      },
    })
  })

  it('validates required fields and emits decline / cancel', async () => {
    const wrapper = mount(McpElicitationCard, {
      props: { elicitation: sampleElicitation() },
    })

    await wrapper.get('[data-elicitation-form]').trigger('submit')
    expect(wrapper.get('[data-elicitation-error]').text()).toContain('Notify Email is required')
    expect(wrapper.emitted('respond')).toBeUndefined()

    await wrapper.get('[data-elicitation-decline]').trigger('click')
    await wrapper.get('[data-elicitation-cancel]').trigger('click')
    expect(wrapper.emitted('respond')).toEqual([
      [{ action: 'decline' }],
      [{ action: 'cancel' }],
    ])
  })

  it('shows waiting state for non-target viewers and clears form when resolved', async () => {
    const wrapper = mount(McpElicitationCard, {
      props: {
        elicitation: sampleElicitation({ canAccept: false, canDecline: true }),
      },
    })

    expect(wrapper.find('[data-elicitation-form]').exists()).toBe(false)
    expect(wrapper.get('[data-elicitation-waiting]').text()).toContain('Jeff')
    expect(wrapper.find('[data-elicitation-decline]').exists()).toBe(true)

    await wrapper.setProps({ elicitation: sampleElicitation({ status: 'accepted', canAccept: false, canDecline: false }) })
    expect(wrapper.get('[data-elicitation-outcome]').text()).toContain('Deploy MCP')
  })
})
