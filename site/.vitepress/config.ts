import { defineConfig } from 'vitepress'

const rawBase = process.env.VITEPRESS_BASE || '/meshstead/'
const base = rawBase.endsWith('/') ? rawBase : `${rawBase}/`

export default defineConfig({
  base,
  title: 'Meshstead',
  description:
    'Self-hosted home for AI agents with multi-user accounts, isolated sandboxes, and credential custody.',
  cleanUrls: true,
  lastUpdated: true,
  ignoreDeadLinks: false,

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: `${base}meshstead.svg` }],
    ['meta', { name: 'theme-color', content: '#2e6b4e' }],
    ['meta', { property: 'og:type', content: 'website' }],
    ['meta', { property: 'og:title', content: 'Meshstead: Self-hosted home for AI agents' }],
    [
      'meta',
      {
        property: 'og:description',
        content:
          'Multi-user, self-hosted AI agent server with isolated workspaces, credential custody, and messaging bridges.',
      },
    ],
    ['meta', { property: 'og:image', content: `${base}screenshots/hero-chat-preview-garden-light.png` }],
  ],

  themeConfig: {
    logo: '/meshstead.svg',
    siteTitle: 'Meshstead',

    nav: [
      { text: 'Guide', link: '/guide/what-is-meshstead', activeMatch: '^/guide/' },
      { text: 'Deploy', link: '/deploy/hardened', activeMatch: '^/deploy/' },
      { text: 'Reference', link: '/reference/architecture', activeMatch: '^/reference/' },
      { text: 'Quickstart', link: '/guide/quickstart' },
    ],

    sidebar: {
      '/guide/': [
        {
          text: 'Getting Started',
          items: [
            { text: 'What is Meshstead?', link: '/guide/what-is-meshstead' },
            { text: 'Quickstart', link: '/guide/quickstart' },
            { text: 'Spaces & Privacy', link: '/guide/spaces-and-privacy' },
          ],
        },
        {
          text: 'Agents & Workspaces',
          items: [
            { text: 'Models & Routing', link: '/guide/models-and-routing' },
            { text: 'Workspaces & Sandbox', link: '/guide/workspaces' },
            { text: 'meshstead-node (Local Device)', link: '/guide/meshstead-node' },
            { text: 'External Agents (ACP & A2A)', link: '/guide/external-agents' },
          ],
        },
        {
          text: 'Channels & Extensions',
          items: [
            { text: 'Messaging Channels', link: '/guide/channels' },
            { text: 'Channel Bridges (bridge-v1)', link: '/guide/channel-bridges' },
            { text: 'Plugins & Extension Packs', link: '/guide/extensions' },
          ],
        },
      ],
      '/deploy/': [
        {
          text: 'Deployment & Security',
          items: [
            { text: 'Hardened Production', link: '/deploy/hardened' },
            { text: 'Homelab & Tailscale HTTPS', link: '/deploy/homelab-https' },
            { text: 'Operations & Rollback', link: '/deploy/operations' },
            { text: 'Security Model', link: '/deploy/security' },
          ],
        },
      ],
      '/reference/': [
        {
          text: 'Reference',
          items: [
            { text: 'Architecture', link: '/reference/architecture' },
            { text: 'Harness Design & Research', link: '/reference/harness-design' },
            { text: 'Roadmap', link: '/reference/roadmap' },
            { text: 'Contributing & Testing', link: '/reference/contributing' },
          ],
        },
      ],
    },

    search: {
      provider: 'local',
    },

    socialLinks: [{ icon: 'github', link: 'https://github.com/ihntlabs/meshstead' }],

    editLink: {
      pattern: 'https://github.com/ihntlabs/meshstead/edit/main/site/:path',
      text: 'Edit this page on GitHub',
    },

    outline: {
      level: [2, 3],
      label: 'On this page',
    },

    footer: {
      message: 'Released under the GNU Affero General Public License v3.0 only (AGPL-3.0-only).',
      copyright: 'Meshstead · Self-hosted, multi-user AI agents.',
    },
  },
})
