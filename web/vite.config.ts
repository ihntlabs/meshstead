/// <reference types="vitest/config" />
import { fileURLToPath, URL } from 'node:url'
import tailwindcss from '@tailwindcss/vite'
import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vite'

// The ASP.NET host serves the built app from wwwroot; in development Vite proxies to it.
const api = process.env.MESHSTEAD_API ?? 'http://localhost:5000'

export default defineConfig({
  plugins: [vue(), tailwindcss()],
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) },
  },
  server: {
    proxy: {
      '/api': { target: api, changeOrigin: false },
      '/hubs': { target: api, changeOrigin: false, ws: true },
    },
  },
  build: {
    outDir: '../src/Meshstead.Web/wwwroot',
    emptyOutDir: true,
    rolldownOptions: {
      output: {
        codeSplitting: {
          minSize: 10_000,
          groups: [
            {
              name: 'vendor-markdown',
              test: /node_modules[\\/](markdown-it|highlight\.js|dompurify)/,
              priority: 30,
            },
            {
              name: 'vendor-signalr',
              test: /node_modules[\\/]@microsoft[\\/]signalr/,
              priority: 30,
            },
            {
              name: 'vendor-query',
              test: /node_modules[\\/]@tanstack[\\/]/,
              priority: 30,
            },
            {
              name: 'ui-primitives',
              test: /([\\/]src[\\/]shared[\\/]ui[\\/]|node_modules[\\/](reka-ui|@lucide[\\/]vue|class-variance-authority|clsx|tailwind-merge))/,
              priority: 20,
            },
          ],
        },
      },
    },
  },
  test: {
    environment: 'jsdom',
    include: ['tests/**/*.spec.ts', 'src/**/__tests__/*.spec.ts'],
    setupFiles: ['tests/setup.ts'],
    // Dates read as the viewer's local day (the archived banner says "12 November"); pinned so a spec gives the same answer on any machine.
    env: { TZ: 'UTC' },
    // Not because any spec is slow: with a worker per core and a jsdom per file the workers are CPU-starved under load, and a trivial
    // spec whose timers fire late has hit the 5 s default (the worst logged run took about 16 s, so this is headroom, not a guarantee).
    // A real hang still fails.
    testTimeout: 15_000,
    hookTimeout: 15_000,
  },
})
