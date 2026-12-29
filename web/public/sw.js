// Meshstead service worker: offline shell fallback + Web Push notifications.

// Bump SHELL_CACHE whenever editing /offline.html, /offline.js, or other precached shell assets.
const SHELL_CACHE = 'meshstead-shell-v2'
const SHELL_ASSETS = ['/offline.html', '/offline.js', '/meshstead.svg', '/icon-192.png']
const CACHE_FIRST_ASSETS = new Set(SHELL_ASSETS.filter((asset) => asset !== '/offline.html'))

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches
      .open(SHELL_CACHE)
      .then((cache) => Promise.allSettled(SHELL_ASSETS.map((url) => cache.add(url).catch(() => undefined))))
      .then(() => self.skipWaiting()),
  )
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) => Promise.all(keys.filter((key) => key.startsWith('meshstead-shell-') && key !== SHELL_CACHE).map((key) => caches.delete(key))))
      .then(() => self.clients.claim()),
  )
})

self.addEventListener('fetch', (event) => {
  if (event.request.method !== 'GET') return

  const url = new URL(event.request.url)
  if (url.origin !== self.location.origin) return

  // Never cache API, SignalR hub, OpenAI-compatible, or health endpoints.
  if (/^\/(api|hubs|v1|health)(\/|$)/.test(url.pathname)) return

  if (event.request.mode === 'navigate') {
    event.respondWith(
      fetch(event.request).catch(async () => {
        const offline = await caches.match('/offline.html')
        return offline || Response.error()
      }),
    )
    return
  }

  if (CACHE_FIRST_ASSETS.has(url.pathname)) {
    event.respondWith(caches.match(event.request).then((cached) => cached || fetch(event.request)))
  }
})

self.addEventListener('push', (event) => {
  let payload = {}
  try {
    payload = event.data ? event.data.json() : {}
  } catch {
    payload = { body: event.data ? event.data.text() : '' }
  }

  const title = typeof payload.title === 'string' && payload.title ? payload.title : 'Meshstead'
  const body = typeof payload.body === 'string' ? payload.body : ''
  const url = typeof payload.url === 'string' && payload.url.startsWith('/') ? payload.url : '/'
  const tag = typeof payload.tag === 'string' && payload.tag ? payload.tag : undefined

  event.waitUntil(
    self.registration.showNotification(title, {
      body,
      tag,
      icon: '/icon-192.png',
      badge: '/icon-192.png',
      data: { url },
    }),
  )
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const rawUrl = event.notification.data && typeof event.notification.data.url === 'string' ? event.notification.data.url : '/'
  const targetUrl = new URL(rawUrl.startsWith('/') ? rawUrl : '/', self.location.origin).href

  event.waitUntil(
    self.clients.matchAll({ type: 'window', includeUncontrolled: true }).then(async (clients) => {
      for (const client of clients) {
        if (client.url.startsWith(self.location.origin) && 'focus' in client) {
          if ('navigate' in client && client.url !== targetUrl) {
            try {
              await client.navigate(targetUrl)
            } catch {
              // ignore navigation restrictions and fall through to focus
            }
          }
          return client.focus()
        }
      }
      if (self.clients.openWindow) return self.clients.openWindow(targetUrl)
      return undefined
    }),
  )
})
