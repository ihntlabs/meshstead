<script setup lang="ts">
import { ArrowRight, GitBranch, Kanban, MessageSquare, ShieldCheck, Smartphone } from '@lucide/vue'
import { withBase } from 'vitepress'
import { computed, shallowRef, useId, type Component } from 'vue'

interface ShowcaseItem {
  id: string
  label: string
  eyebrow: string
  title: string
  caption: string
  image: string
  alt: string
  urlBar: string
  portrait?: boolean
  themeNote: string
  docHref: string
  docLabel: string
  icon: Component
}

const items: ShowcaseItem[] = [
  {
    id: 'chat-preview',
    label: 'Chat & Live Preview',
    eyebrow: 'Garden Light',
    title: 'Conversations with live workspace previews',
    caption:
      'Agents stream structured UI cards inline while dev servers run safely inside isolated sandboxes. Open the live preview beside the thread on desktop or tap the 44px Live Preview action on mobile.',
    image: '/screenshots/hero-chat-preview-garden-light.png',
    alt: 'Meshstead Garden Tracker shared room showing an inline Weekend Planting Plan UI card alongside a live Vite preview panel in Garden Light theme.',
    urlBar: 'localhost:8080 · Garden Tracker · Live Preview',
    themeNote: 'Shared room · 2 people · 2 agents',
    docHref: '/guide/workspaces',
    docLabel: 'Explore workspaces & previews',
    icon: MessageSquare,
  },
  {
    id: 'local-clone',
    label: 'Local Git Clone',
    eyebrow: 'Wall 2 · Device Isolation',
    title: 'Work on your repo without touching your working tree',
    caption:
      'Run meshstead-node run --clone to route private 1-on-1 agent tasks into isolated local Git clones under ~/.local/share/meshstead-node/clones/. Uncommitted edits stay untouched, with a 1-click git fetch handoff.',
    image: '/screenshots/workspace-switcher-clone-garden-light.png',
    alt: 'Meshstead workspace switcher showing Local Git Clone selected with untouched working tree badge and a copyable git fetch command.',
    urlBar: 'localhost:8080 · Scout · Workspace Switcher',
    themeNote: 'meshstead-node --clone isolation',
    docHref: '/guide/meshstead-node',
    docLabel: 'Read the meshstead-node guide',
    icon: GitBranch,
  },
  {
    id: 'kanban-boards',
    label: 'Kanban Agent Boards',
    eyebrow: 'Dusk Dark',
    title: 'Assign work cards across people and specialist agents',
    caption:
      'Coordinate backlog items, review queues, and automated runs in one place. Auto-dispatch runs cards through durable Wolverine sagas with approval checkpoints when sensitive actions need a human.',
    image: '/screenshots/boards-agents-dusk-dark.png',
    alt: 'Meshstead Work boards in Dusk Dark theme showing Backlog, Ready, and In Progress columns with tasks assigned to Maya Chen, Sam Patel, Scout, and Steward.',
    urlBar: 'localhost:8080 · Work boards · v0.1.0 Launch',
    themeNote: 'Dusk Dark · Durable saga dispatch',
    docHref: '/reference/architecture',
    docLabel: 'See how sagas orchestrate work',
    icon: Kanban,
  },
  {
    id: 'channel-bridges',
    label: 'Channel Bridges',
    eyebrow: 'bridge-v1 Protocol',
    title: 'Connect Matrix, Signal, WhatsApp, and custom HTTP bots',
    caption:
      'Alongside built-in Telegram, Discord, and Slack bots, out-of-process bridge-v1 bridges use HMAC-SHA256 signing, ±300s replay protection, capability flags, and opt-in private/LAN routing.',
    image: '/screenshots/admin-integrations-bridges-garden-dark.png',
    alt: 'Meshstead Admin Integrations and Bots page showing Matrix Home configured as a bridge-v1 HTTP bridge with signing secret and capability badges.',
    urlBar: 'localhost:8080 · Admin · Integrations & Bots',
    themeNote: 'HMAC-SHA256 signed · Org-scoped',
    docHref: '/guide/channel-bridges',
    docLabel: 'Read the bridge-v1 spec',
    icon: ShieldCheck,
  },
  {
    id: 'mobile-approvals',
    label: 'Mobile & Approvals',
    eyebrow: 'PWA · Touch-First',
    title: 'Approve sensitive tool calls from your phone',
    caption:
      'Install Meshstead as a Web PWA with Web Push notifications. Sensitive shell, credentialed, or destructive calls pause behind calm, viewport-safe approval cards with clear Deny and Approve once actions.',
    image: '/screenshots/mobile-chat-approval-garden-dark.png',
    alt: 'Mobile view of Meshstead in Garden Dark theme showing a compact Live Preview action and a Steward requires approval card with Approve once and Deny buttons.',
    urlBar: 'Mobile PWA · 390×844 touch viewport',
    portrait: true,
    themeNote: 'Per-person ApprovalAuthority',
    docHref: '/deploy/security',
    docLabel: 'Understand the security walls',
    icon: Smartphone,
  },
]

const activeId = shallowRef(items[0].id)
const tabsBaseId = useId()
const activeItem = computed(() => items.find((item) => item.id === activeId.value) ?? items[0])

function selectByIndex(index: number) {
  const normalized = (index + items.length) % items.length
  activeId.value = items[normalized].id
}

function focusTab(index: number) {
  const normalized = (index + items.length) % items.length
  document.getElementById(`${tabsBaseId}-tab-${items[normalized].id}`)?.focus()
}

function handleTabKeydown(event: KeyboardEvent, index: number) {
  if (event.key === 'ArrowRight') {
    event.preventDefault()
    selectByIndex(index + 1)
    focusTab(index + 1)
  } else if (event.key === 'ArrowLeft') {
    event.preventDefault()
    selectByIndex(index - 1)
    focusTab(index - 1)
  } else if (event.key === 'Home') {
    event.preventDefault()
    selectByIndex(0)
    focusTab(0)
  } else if (event.key === 'End') {
    event.preventDefault()
    selectByIndex(items.length - 1)
    focusTab(items.length - 1)
  }
}
</script>

<template>
  <div class="ms-showcase">
    <div class="ms-tablist" role="tablist" aria-label="Meshstead product screenshots">
      <button
        v-for="(item, index) in items"
        :id="`${tabsBaseId}-tab-${item.id}`"
        :key="item.id"
        type="button"
        role="tab"
        class="ms-tab"
        :class="{ 'is-active': item.id === activeId }"
        :aria-selected="item.id === activeId"
        :aria-controls="`${tabsBaseId}-panel-${item.id}`"
        :tabindex="item.id === activeId ? 0 : -1"
        @click="activeId = item.id"
        @keydown="handleTabKeydown($event, index)"
      >
        <component :is="item.icon" :size="16" aria-hidden="true" />
        <span>{{ item.label }}</span>
      </button>
    </div>

    <div
      :id="`${tabsBaseId}-panel-${activeItem.id}`"
      role="tabpanel"
      :aria-labelledby="`${tabsBaseId}-tab-${activeItem.id}`"
      class="ms-panel"
    >
      <div class="ms-frame-stage" :class="{ 'is-portrait': activeItem.portrait }">
        <figure v-if="!activeItem.portrait" class="ms-browser-frame">
          <div class="ms-browser-bar" aria-hidden="true">
            <span class="ms-dots"><i /><i /><i /></span>
            <span class="ms-url-pill">{{ activeItem.urlBar }}</span>
            <span class="ms-theme-pill">{{ activeItem.themeNote }}</span>
          </div>
          <img :src="withBase(activeItem.image)" :alt="activeItem.alt" class="ms-frame-img" loading="lazy" />
        </figure>

        <figure v-else class="ms-phone-frame">
          <div class="ms-phone-notch" aria-hidden="true" />
          <img :src="withBase(activeItem.image)" :alt="activeItem.alt" class="ms-phone-img" loading="lazy" />
        </figure>
      </div>

      <div class="ms-caption-bar">
        <div class="ms-caption-copy">
          <span class="ms-caption-eyebrow">{{ activeItem.eyebrow }}</span>
          <h3 class="ms-caption-title">{{ activeItem.title }}</h3>
          <p class="ms-caption-text">{{ activeItem.caption }}</p>
        </div>
        <a :href="withBase(activeItem.docHref)" class="ms-caption-link">
          <span>{{ activeItem.docLabel }}</span>
          <ArrowRight :size="16" aria-hidden="true" />
        </a>
      </div>
    </div>
  </div>
</template>
