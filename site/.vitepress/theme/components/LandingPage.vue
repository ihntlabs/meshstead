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
    title: 'Identity & Scope',
    where: 'Enforced in core',
    icon: ShieldCheck,
    summary:
      'Every person signs in with their own passkey, password, or OIDC/SSO account. Private 1-on-1 rooms, learned memories, scheduled jobs, and session_search stay strictly isolated from other people and shared rooms.',
    points: [
      'Per-person ApprovalAuthority for sensitive tool calls',
      'Audience-scoped memory, knowledge, and search results',
      'Private devices locked strictly to 1-on-1 chats',
    ],
  },
  {
    number: 'Wall 02',
    accent: 'hearth',
    title: 'Execution Isolation',
    where: 'sandbox & meshstead-node',
    icon: Box,
    summary:
      'Agents never execute commands on the host OS or inside core. Pick Cloud Hypervisor KVM microVMs on Linux x86_64, isolated container workspaces everywhere else, or local Git clones via meshstead-node --clone.',
    points: [
      'Zero direct access to Postgres, LLM keys, or core state',
      'Hardlink checkpoints, undo/redo, and isolated live previews',
      'Symlink/TOCTOU containment on paired local devices',
    ],
  },
  {
    number: 'Wall 03',
    accent: 'notice',
    title: 'Credential Custody',
    where: 'SecretBox & HTTP brokers',
    icon: KeyRound,
    summary:
      'API keys, Vault secrets, Git Smart-HTTP/SSH tokens, and OAuth refresh tokens stay inside core. Workspaces receive opaque meshstead_sec_* placeholders injected only on pinned outbound hosts.',
    points: [
      'Host-pinning blocks cross-host leaks (SecretHostMismatch)',
      'Lazy single-flight OAuth refresh via ConnectionTokenRefresher',
      'Envelope encryption backed by a 256-bit KEK outside /data',
    ],
  },
]

const pillars = [
  {
    icon: Users,
    title: 'Multi-User Spaces',
    description:
      'Built for households, families, and small teams. Give everyone private 1-on-1 chats alongside shared rooms, Kanban work boards, shared lists, and scoped knowledge collections.',
    href: '/guide/spaces-and-privacy',
    linkLabel: 'Spaces & privacy',
  },
  {
    icon: MessageSquare,
    title: 'Messaging Everywhere',
    description:
      'Installable Web PWA with Web Push, native Telegram, Discord, and Slack bots, plus HMAC-SHA256 signed bridge-v1 HTTP bridges for Matrix, Signal, WhatsApp, and Microsoft Teams.',
    href: '/guide/channel-bridges',
    linkLabel: 'Channels & bridge-v1',
  },
  {
    icon: Cpu,
    title: 'Bring Any Model & Local-First Routing',
    description:
      'Mix Anthropic, OpenAI, Google Gemini, OpenRouter, DeepSeek, Groq, Ollama, and LM Studio. Run turns on a fast local model first and escalate automatically only when verification flags friction.',
    href: '/guide/models-and-routing',
    linkLabel: 'Models & routing',
  },
  {
    icon: Laptop,
    title: 'Desktop Co-Creation',
    description:
      'Pair your workstation with meshstead-node for isolated --clone Git workspaces, local shell approvals, opt-in CUA desktop control, Blender/Godot/Unity MCP presets, and headless LAN bridges.',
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
            Run one calm, private workspace for your household or small team. Everyone gets their own account, private
            1-on-1 chats, and shared rooms — while agents work in isolated sandboxes and reach you across the web,
            Telegram, Discord, Slack, and custom <code>bridge-v1</code> bridges.
          </p>

          <div class="ms-hero-actions">
            <a :href="withBase('/guide/quickstart')" class="ms-btn ms-btn-primary">
              <span>Quickstart in 60s</span>
              <ArrowRight :size="17" aria-hidden="true" />
            </a>
            <a
              href="https://github.com/jeffcj/meshstead"
              target="_blank"
              rel="noopener noreferrer"
              class="ms-btn ms-btn-secondary"
            >
              <span>GitHub</span>
            </a>
          </div>

          <QuickstartCopyBar />

          <p class="ms-hero-note">
            Zero-config defaults on Linux, macOS (Apple Silicon &amp; Intel), Windows (WSL2), ARM64, and non-KVM VPSes.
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
          <span class="ms-kicker">Architecture by default</span>
          <h2 id="walls-heading" class="ms-section-title">Three structural security walls</h2>
          <p class="ms-section-subtitle">
            Instead of trusting prompts to behave, Meshstead enforces identity, isolation, and credential custody in
            separate processes and storage boundaries.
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
            <span>Read the complete security model</span>
            <ArrowRight :size="15" aria-hidden="true" />
          </a>
        </div>
      </div>
    </section>

    <section class="ms-section" aria-labelledby="showcase-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Real Chromium captures</span>
          <h2 id="showcase-heading" class="ms-section-title">See Meshstead across desktop and mobile</h2>
          <p class="ms-section-subtitle">
            Switch between live workspace previews, local Git clone isolation, Kanban agent boards, out-of-process
            bridges, and mobile approval cards.
          </p>
        </header>
        <ShowcaseTabs />
      </div>
    </section>

    <section class="ms-section ms-section-alt" aria-labelledby="pillars-heading">
      <div class="ms-container">
        <header class="ms-section-header">
          <span class="ms-kicker">Built for real life</span>
          <h2 id="pillars-heading" class="ms-section-title">Everything stays in your house, under your rules</h2>
          <p class="ms-section-subtitle">
            Start lean with zero required add-ons, then opt into plugins, extension packs, MCP servers, Mail &amp;
            Calendar, and Home Assistant only when you want them.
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
          <span class="ms-kicker">Grow at your own pace</span>
          <h2 id="deploy-heading" class="ms-section-title">Quickstart locally, harden for the internet</h2>
          <p class="ms-section-subtitle">
            The same .NET 10, Wolverine, Marten, and PostgreSQL/<code>pgvector</code> stack runs on a laptop in sixty
            seconds or behind Caddy HTTPS with Cloud Hypervisor microVMs.
          </p>
        </header>

        <div class="ms-compare-grid">
          <article class="ms-compare-card">
            <div class="ms-compare-head">
              <span class="ms-compare-icon" aria-hidden="true"><Server :size="18" /></span>
              <span class="ms-compare-badge">Personal &amp; LAN</span>
            </div>
            <h3 class="ms-compare-title">Quickstart Stack</h3>
            <p class="ms-compare-desc">
              Single Compose file with zero <code>.env</code> setup. Runs on Linux, macOS, WSL2, ARM64, and VPSes
              without <code>/dev/kvm</code>.
            </p>
            <code class="ms-compare-cmd">docker compose -f deploy/compose.quickstart.yaml up -d</code>
            <ul class="ms-compare-list">
              <li>Container workspace isolation with hardlink checkpoints</li>
              <li>Auto-generated 256-bit key in <code>core-data</code></li>
              <li>Live previews on <code>http://*.preview.localhost:8080</code></li>
            </ul>
            <a :href="withBase('/guide/quickstart')" class="ms-btn ms-btn-secondary ms-compare-cta">
              <span>Start in 60 seconds</span>
            </a>
          </article>

          <article class="ms-compare-card is-hardened">
            <div class="ms-compare-head">
              <span class="ms-compare-icon is-fern" aria-hidden="true"><Lock :size="18" /></span>
              <span class="ms-compare-badge is-fern">Internet-facing</span>
            </div>
            <h3 class="ms-compare-title">Hardened Production</h3>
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
              <span>Hardened deployment guide</span>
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
          <a href="https://github.com/jeffcj/meshstead" target="_blank" rel="noopener noreferrer">GitHub</a>
        </nav>
      </div>
    </footer>
  </div>
</template>
