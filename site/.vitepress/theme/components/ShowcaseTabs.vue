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
    title: 'Chat with live workspace previews',
    caption:
      'Agents stream structured cards inline while dev servers run inside isolated sandboxes. Open the preview panel beside the chat on desktop, or open it from the chat bar on a phone.',
    image: '/screenshots/hero-chat-preview-garden-light.png',
    alt: 'Meshstead Garden Tracker shared room showing an inline Weekend Planting Plan UI card alongside a live Vite preview panel in Garden Light theme.',
    urlBar: 'localhost:8080 · Garden Tracker · Live Preview',
    themeNote: 'Shared room · 2 people · 2 agents',
    docHref: '/guide/workspaces',
    docLabel: 'Workspaces and previews',
    icon: MessageSquare,
  },
  {
    id: 'local-clone',
    label: 'Local Git Clone',
    eyebrow: 'Local companion',
    title: 'Work on a repo without touching your working tree',
    caption:
      'Run meshstead-node run --clone to point private 1-on-1 tasks at an isolated local clone under ~/.local/share/meshstead-node/clones/. Uncommitted edits stay untouched, with a copyable git fetch command when you are ready to pull changes in.',
    image: '/screenshots/workspace-switcher-clone-garden-light.png',
    alt: 'Meshstead workspace switcher showing Local Git Clone selected with untouched working tree badge and a copyable git fetch command.',
    urlBar: 'localhost:8080 · Scout · Workspace Switcher',
    themeNote: 'meshstead-node --clone',
    docHref: '/guide/meshstead-node',
    docLabel: 'Read the meshstead-node guide',
    icon: GitBranch,
  },
  {
    id: 'kanban-boards',
    label: 'Kanban Agent Boards',
    eyebrow: 'Dusk Dark',
    title: 'Assign board cards to people and agents',
    caption:
      'Track backlog items, reviews, and background runs on one board. Auto-dispatch runs cards through durable workflows and pauses for human approval before sensitive actions.',
    image: '/screenshots/boards-agents-dusk-dark.png',
    alt: 'Meshstead Work boards in Dusk Dark theme showing Backlog, Ready, and In Progress columns with tasks assigned to Maya Chen, Sam Patel, Scout, and Steward.',
    urlBar: 'localhost:8080 · Work boards · v0.1.0 Launch',
    themeNote: 'Dusk Dark · Durable dispatch',
    docHref: '/reference/architecture',
    docLabel: 'How orchestration works',
    icon: Kanban,
  },
  {
    id: 'channel-bridges',
    label: 'Channel Bridges',
    eyebrow: 'bridge-v1',
    title: 'Connect Matrix, Signal, WhatsApp, and custom HTTP bots',
    caption:
      'Built-in bots cover Telegram, Discord, and Slack. Out-of-process bridge-v1 bridges add other chat platforms over signed HMAC-SHA256 HTTP with replay protection and optional LAN routing.',
    image: '/screenshots/admin-integrations-bridges-garden-dark.png',
    alt: 'Meshstead Admin Integrations and Bots page showing Matrix Home configured as a bridge-v1 HTTP bridge with signing secret and capability badges.',
    urlBar: 'localhost:8080 · Admin · Integrations & Bots',
    themeNote: 'HMAC-SHA256 · Org-scoped',
    docHref: '/guide/channel-bridges',
    docLabel: 'Read the bridge-v1 spec',
    icon: ShieldCheck,
  },
  {
    id: 'mobile-approvals',
    label: 'Mobile & Approvals',
    eyebrow: 'Mobile PWA',
    title: 'Approve sensitive tool calls from your phone',
    caption:
      'Install Meshstead on your phone with Web Push notifications. Shell commands, credentialed requests, and destructive tools wait behind Approve once and Deny prompts.',
    image: '/screenshots/mobile-chat-approval-garden-dark.png',
    alt: 'Mobile view of Meshstead in Garden Dark theme showing a compact Live Preview action and a Steward requires approval card with Approve once and Deny buttons.',
    urlBar: 'Mobile PWA · 390x844',
    portrait: true,
    themeNote: 'Per-person approvals',
    docHref: '/deploy/security',
    docLabel: 'Read the security model',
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
