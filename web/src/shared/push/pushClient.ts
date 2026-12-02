import { registerPushDevice, syncPushDevice, unsubscribePushDevice, type PushDeviceView } from '@/features/settings/pushApi'

export type PushSupportReason = 'ok' | 'ios-home-screen' | 'insecure' | 'unsupported' | 'denied'

export type PushSupport = {
  supported: boolean
  reason: PushSupportReason
}

/** Detects whether Web Push can work in the current browser context, including the iOS Home Screen requirement. */
export function detectPushSupport(): PushSupport {
  if (typeof window === 'undefined' || typeof navigator === 'undefined') {
    return { supported: false, reason: 'unsupported' }
  }
  const ua = navigator.userAgent || ''
  const isIos = /iPad|iPhone|iPod/.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1)
  const standalone =
    window.matchMedia?.('(display-mode: standalone)')?.matches === true ||
    (navigator as Navigator & { standalone?: boolean }).standalone === true

  if (isIos && !standalone) {
    return { supported: false, reason: 'ios-home-screen' }
  }
  if (!window.isSecureContext) {
    return { supported: false, reason: 'insecure' }
  }
  if (!('serviceWorker' in navigator) || !('PushManager' in window) || typeof Notification === 'undefined') {
    return { supported: false, reason: 'unsupported' }
  }
  if (Notification.permission === 'denied') {
    return { supported: false, reason: 'denied' }
  }
  return { supported: true, reason: 'ok' }
}

/** Short human label for the current browser and OS. */
export function detectDeviceLabel(): string {
  if (typeof navigator === 'undefined') return 'Browser'
  const ua = navigator.userAgent || ''
  const browser =
    /EdgA|EdgiOS|Edg\//.test(ua) ? 'Edge'
    : /FxiOS|Firefox\//.test(ua) ? 'Firefox'
    : /CriOS|Chrome\//.test(ua) ? 'Chrome'
    : /Safari\//.test(ua) ? 'Safari'
    : 'Browser'

  const os =
    /iPhone/.test(ua) ? 'iPhone'
    : /iPad/.test(ua) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1) ? 'iPad'
    : /Android/.test(ua) ? 'Android'
    : /Mac OS X|Macintosh/.test(ua) ? 'macOS'
    : /Windows/.test(ua) ? 'Windows'
    : /Linux/.test(ua) ? 'Linux'
    : ''

  return os ? `${browser} on ${os}` : browser
}

export function urlBase64ToUint8Array(base64Url: string): Uint8Array<ArrayBuffer> {
  const padded = base64Url + '='.repeat((4 - (base64Url.length % 4)) % 4)
  const base64 = padded.replace(/-/g, '+').replace(/_/g, '/')
  const raw = atob(base64)
  const bytes = new Uint8Array(new ArrayBuffer(raw.length))
  for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i)
  return bytes
}

function arrayBufferToBase64Url(buffer: ArrayBuffer | null): string {
  if (!buffer) return ''
  const bytes = new Uint8Array(buffer)
  let binary = ''
  for (let i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]!)
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

async function getReadyRegistration(): Promise<ServiceWorkerRegistration | null> {
  if (typeof navigator === 'undefined' || !('serviceWorker' in navigator)) return null
  await navigator.serviceWorker.register('/sw.js', { scope: '/' })
  return navigator.serviceWorker.ready
}

export async function getCurrentPushSubscription(): Promise<PushSubscription | null> {
  if (typeof navigator === 'undefined' || !('serviceWorker' in navigator)) return null
  const reg = await navigator.serviceWorker.getRegistration('/')
  return reg ? reg.pushManager.getSubscription() : null
}

/** Requests notification permission, subscribes this browser with the install VAPID key, and registers the device on the server. */
export async function enableBrowserPush(vapidPublicKey: string): Promise<PushDeviceView> {
  const permission = await Notification.requestPermission()
  if (permission !== 'granted') {
    throw new Error(permission === 'denied' ? 'Notifications are blocked in browser settings.' : 'Notification permission was not granted.')
  }

  const reg = await getReadyRegistration()
  if (!reg) throw new Error('Service workers are not available in this browser.')

  let sub = await reg.pushManager.getSubscription()
  if (!sub) {
    sub = await reg.pushManager.subscribe({
      userVisibleOnly: true,
      applicationServerKey: urlBase64ToUint8Array(vapidPublicKey),
    })
  }

  const p256dh = arrayBufferToBase64Url(sub.getKey('p256dh'))
  const auth = arrayBufferToBase64Url(sub.getKey('auth'))
  if (!p256dh || !auth) throw new Error('Browser push subscription is missing encryption keys.')

  return registerPushDevice({
    endpoint: sub.endpoint,
    p256dh,
    auth,
    label: detectDeviceLabel(),
  })
}

/** Unsubscribes this browser and removes its device record on the server. */
export async function disableBrowserPush(): Promise<void> {
  const sub = await getCurrentPushSubscription()
  if (!sub) return
  try {
    await unsubscribePushDevice(sub.endpoint)
  } finally {
    await sub.unsubscribe().catch(() => {})
  }
}

/**
 * Registers /sw.js and refreshes this browser's existing push subscription stamp on authenticated load.
 * If this browser belongs to another person's prior sign-in, drops the stale device and unsubscribes locally.
 */
export async function syncPushOnBoot(): Promise<string | null> {
  try {
    if (typeof window === 'undefined' || !window.isSecureContext || !('serviceWorker' in navigator)) return null
    const reg = await getReadyRegistration()
    const sub = await reg?.pushManager.getSubscription()
    if (!sub) return null
    const res = await syncPushDevice(sub.endpoint)
    if (res.status === 'other-person') {
      await sub.unsubscribe().catch(() => {})
      return null
    }
    return res.deviceId
  } catch {
    return null
  }
}

/** Best-effort removal of this browser's push subscription right before signing out. */
export async function unsubscribePushOnSignOut(): Promise<void> {
  try {
    await disableBrowserPush()
  } catch {
    // Ignore errors during sign-out cleanup.
  }
}
