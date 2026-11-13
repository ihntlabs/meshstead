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
  },
  test: {
    environment: 'jsdom',
    include: ['tests/**/*.spec.ts'],
    // Dates read as the viewer's local day (the archived banner says "12 November"); pinned so a spec gives the same answer on any machine.
    env: { TZ: 'UTC' },
  },
})
