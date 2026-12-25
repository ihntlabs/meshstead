<script setup lang="ts">
import {
  ArrowRight,
  Box,
  Cpu,
  KeyRound,
  Laptop,
  Lock,
  MessageSquare,
  Server,
  ShieldCheck,
  Users,
} from '@lucide/vue'
import { withBase } from 'vitepress'
import QuickstartCopyBar from './QuickstartCopyBar.vue'
import ShowcaseTabs from './ShowcaseTabs.vue'

const walls = [
  {
    number: 'Wall 01',
    accent: 'fern',
    title: 'Identity & scope',
    where: 'Core server',
    icon: ShieldCheck,
    summary:
      'Every person signs in with a passkey, password, or SSO account. Private 1-on-1 chats, memories, scheduled jobs, and search results stay separate from shared rooms and other people.',
    points: [
      'Per-person approval prompts for sensitive tools',
      'Private memories never surface in shared rooms',
      'Paired local devices work only in private 1-on-1 chats',
    ],
  },
  {
    number: 'Wall 02',
    accent: 'hearth',
    title: 'Execution isolation',
    where: 'Sandbox & local node',
    icon: Box,
    summary:
      'Agents never run commands on your host OS or inside the core server. Use Cloud Hypervisor microVMs on Linux with KVM, container sandboxes everywhere else, or isolated local Git clones.',
    points: [
      'No access to Postgres, LLM keys, or core state',
      'Automatic turn checkpoints, diffing, and live web previews',
      'Symlink and path checks on paired workstations',
    ],
  },
  {
    number: 'Wall 03',
    accent: 'notice',
    title: 'Credential custody',
    where: 'Secret broker',
    icon: KeyRound,
    summary:
      'API keys, Vault secrets, Git credentials, and OAuth refresh tokens stay inside the core server. Sandboxed commands only see placeholder tokens that get swapped in on approved HTTPS hosts.',
    points: [
      'Host pinning blocks redirects and cross-host leaks',
      'Expired OAuth tokens refresh only after host checks pass',
      'Envelope encryption backed by a 256-bit host key outside backups',
    ],
  },
]

const pillars = [
  {
    icon: Users,
    title: 'Multi-user spaces & mini-apps',
    description:
      'Share one server across a household or small team. Keep 1-on-1 chats private, share rooms and Kanban boards, or publish SQLite-backed mini-apps with photos and shared data to a group or everyone.',
    href: '/guide/spaces-and-privacy',
    linkLabel: 'Spaces & privacy',
  },
  {
    icon: MessageSquare,
    title: 'Chat from any app',
    description:
      'Use the web PWA on desktop and mobile, connect Telegram, Discord, or Slack bots, or wire up Matrix, Signal, and WhatsApp over bridge-v1.',
    href: '/guide/channel-bridges',
    linkLabel: 'Channels & bridge-v1',
  },
  {
    icon: Cpu,
    title: 'Local-first model routing',
    description:
      'Pair local Ollama or LM Studio models with cloud APIs like Anthropic, OpenAI, and Gemini. Handle routine turns locally and escalate to a larger model only when checks fail.',
    href: '/guide/models-and-routing',
    linkLabel: 'Models & routing',
  },
  {
    icon: Laptop,
    title: 'Paired workstations',
    description:
      'Attach your laptop with meshstead-node for isolated --clone Git work, approved local shell commands, desktop automation, and local MCP apps like Blender or Godot.',
    href: '/guide/meshstead-node',
    linkLabel: 'meshstead-node',
  },
]
</script>

<template>
  <div class="ms-landing-wrap">
    <section class="ms-section ms-hero">
      <div class="ms-container ms-hero-inner">
        <div class="ms-hero-copy">
          <div class="ms-eyebrow">
            <span class="ms-eyebrow-dot" aria-hidden="true" />
            <span>v0.1.0 · Open Source · AGPL-3.0</span>
          </div>
          <h1 class="ms-hero-title">A self-hosted home for AI agents.</h1>
          <p class="ms-hero-subtitle">
            Run one server for your household or small team. Everyone gets their own login, private 1-on-1 chats, and
            shared rooms. Agents work inside isolated sandboxes and reply over the web, Telegram, Discord, Slack, or
            your own HTTP bridge.
          </p>

          <div class="ms-hero-actions">
            <a :href="withBase('/guide/quickstart')" class="ms-btn ms-btn-primary">
              <span>Quickstart guide</span>
              <ArrowRight :size="17" aria-hidden="true" />
            </a>
            <a
              href="https://github.com/ihntlabs/meshstead"
              target="_blank"
              rel="noopener noreferrer"
              class="ms-btn ms-btn-secondary"
            >
              <span>GitHub</span>
            </a>
          </div>

          <QuickstartCopyBar />

          <p class="ms-hero-note">
            Runs anywhere Docker runs, with or without KVM. No <code>.env</code> file required to try it locally.
          </p>
        </div>

        <figure class="ms-hero-figure">
          <div class="ms-browser-bar" aria-hidden="true">
            <span class="ms-dots">
              <i />
              <i />
              <i />
            </span>
            <span class="ms-url-pill">localhost:8080 · Garden Tracker</span>
            <span class="ms-frame-badge">Sandbox live</span>
          </div>
          <img
            :src="withBase('/screenshots/hero-chat-preview-garden-light.png')"
            alt="Meshstead chat room in Garden Light theme with an inline Weekend Planting Plan card and live workspace preview pane."
            class="ms-frame-img"
            width="1280"
            height="800"
          />
        </figure>
      </div>
    </section>

    <section class="ms-section ms-section-alt" aria-labelledby="walls-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Security</span>
          <h2 id="walls-heading" class="ms-section-title">Three walls between agents and your data</h2>
          <p class="ms-section-subtitle">
            Prompt instructions break. Meshstead enforces user boundaries, command isolation, and secret custody in
            separate processes.
          </p>
        </header>

        <div class="ms-walls-grid">
          <article v-for="wall in walls" :key="wall.number" class="ms-wall-card" :class="`is-${wall.accent}`">
            <div class="ms-wall-top">
              <span class="ms-wall-num">{{ wall.number }}</span>
              <span class="ms-wall-icon" aria-hidden="true">
                <component :is="wall.icon" :size="20" />
              </span>
            </div>
            <h3 class="ms-wall-title">{{ wall.title }}</h3>
            <p class="ms-wall-where">{{ wall.where }}</p>
            <p class="ms-wall-summary">{{ wall.summary }}</p>
            <ul class="ms-wall-list">
              <li v-for="point in wall.points" :key="point">{{ point }}</li>
            </ul>
          </article>
        </div>

        <div class="ms-section-cta">
          <a :href="withBase('/deploy/security')" class="ms-inline-link">
            <span>Read the security model</span>
            <ArrowRight :size="15" aria-hidden="true" />
          </a>
        </div>
      </div>
    </section>

    <section class="ms-section" aria-labelledby="showcase-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Screenshots</span>
          <h2 id="showcase-heading" class="ms-section-title">Inside the app</h2>
          <p class="ms-section-subtitle">
            Live workspace previews, isolated local Git clones, Kanban boards, custom channel bridges, and mobile
            approvals.
          </p>
        </header>
        <ShowcaseTabs />
      </div>
    </section>

    <section class="ms-section ms-section-alt" aria-labelledby="pillars-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Capabilities</span>
          <h2 id="pillars-heading" class="ms-section-title">Start lean, enable integrations when you need them</h2>
          <p class="ms-section-subtitle">
            Core ships with no required add-ons. Turn on Home Assistant, Mail &amp; Calendar, GitHub, MCP servers, or
            extension packs only when you want them.
          </p>
        </header>

        <div class="ms-pillars-grid">
          <article v-for="pillar in pillars" :key="pillar.title" class="ms-pillar-card">
            <span class="ms-pillar-icon" aria-hidden="true">
              <component :is="pillar.icon" :size="20" />
            </span>
            <h3 class="ms-pillar-title">{{ pillar.title }}</h3>
            <p class="ms-pillar-desc">{{ pillar.description }}</p>
            <a :href="withBase(pillar.href)" class="ms-inline-link">
              <span>{{ pillar.linkLabel }}</span>
              <ArrowRight :size="15" aria-hidden="true" />
            </a>
          </article>
        </div>
      </div>
    </section>

    <section class="ms-section" aria-labelledby="deploy-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Deployment</span>
          <h2 id="deploy-heading" class="ms-section-title">Try it on a laptop, harden it for a server</h2>
          <p class="ms-section-subtitle">
            The same .NET 10, PostgreSQL, and Vue stack starts with one Compose command locally or behind Caddy HTTPS
            with KVM microVMs on a Linux host.
          </p>
        </header>

        <div class="ms-compare-grid">
          <article class="ms-compare-card">
            <div class="ms-compare-head">
              <span class="ms-compare-icon" aria-hidden="true"><Server :size="18" /></span>
              <span class="ms-compare-badge">Personal &amp; LAN</span>
            </div>
            <h3 class="ms-compare-title">Quickstart stack</h3>
            <p class="ms-compare-desc">
              Single Compose file with no <code>.env</code> setup. Runs on Linux, macOS, Windows (WSL2), ARM64, and
              non-KVM hosts.
            </p>
            <code class="ms-compare-cmd">docker compose -f deploy/compose.quickstart.yaml up -d</code>
            <ul class="ms-compare-list">
              <li>Container workspace isolation with hardlink checkpoints</li>
              <li>Auto-generated 256-bit key in <code>core-data</code></li>
              <li>Live previews on <code>http://*.preview.localhost:8080</code></li>
            </ul>
            <a :href="withBase('/guide/quickstart')" class="ms-btn ms-btn-secondary ms-compare-cta">
              <span>Read quickstart</span>
            </a>
          </article>

          <article class="ms-compare-card is-hardened">
            <div class="ms-compare-head">
              <span class="ms-compare-icon is-fern" aria-hidden="true"><Lock :size="18" /></span>
              <span class="ms-compare-badge is-fern">Internet-facing</span>
            </div>
            <h3 class="ms-compare-title">Hardened production</h3>
            <p class="ms-compare-desc">
              Automated setup via <code>deploy/setup.sh</code> with Caddy HTTPS, external host key custody, nightly
              backups, and optional KVM microVMs.
            </p>
            <code class="ms-compare-cmd">sudo deploy/setup.sh --domain meshstead.example.org</code>
            <ul class="ms-compare-list">
              <li>Cloud Hypervisor per-workspace kernel isolation (<code>/dev/kvm</code>)</li>
              <li>Read-only <code>/etc/meshstead/keys/kek</code> outside backups</li>
              <li>Strict HTTPS, passkey RP validation, and egress host floor</li>
            </ul>
            <a :href="withBase('/deploy/hardened')" class="ms-btn ms-btn-primary ms-compare-cta">
              <span>Read production guide</span>
            </a>
          </article>
        </div>
      </div>
    </section>

    <footer class="ms-footer">
      <div class="ms-container ms-footer-inner">
        <div class="ms-footer-brand">
          <img :src="withBase('/meshstead.svg')" alt="" class="ms-footer-logo" width="28" height="28" />
          <div>
            <strong>Meshstead</strong>
            <p>Licensed under GNU Affero General Public License v3.0 only (<code>AGPL-3.0-only</code>).</p>
          </div>
        </div>
        <nav class="ms-footer-links" aria-label="Documentation links">
          <a :href="withBase('/guide/what-is-meshstead')">Guide</a>
          <a :href="withBase('/guide/channel-bridges')">bridge-v1</a>
          <a :href="withBase('/deploy/hardened')">Deploy</a>
          <a :href="withBase('/reference/architecture')">Architecture</a>
          <a :href="withBase('/reference/roadmap')">Roadmap</a>
          <a href="https://github.com/ihntlabs/meshstead" target="_blank" rel="noopener noreferrer">GitHub</a>
        </nav>
      </div>
    </footer>
  </div>
</template>
