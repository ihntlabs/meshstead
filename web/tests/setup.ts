import { notifyManager } from '@tanstack/vue-query'
import { enableAutoUnmount } from '@vue/test-utils'
import { afterEach } from 'vitest'

// TanStack Query batches its notifications through setTimeout(0), but the specs wait with a few rounds of flushPromises (setImmediate), so
// under load a query result could land after the spec had looked. A microtask scheduler makes the notification land inside the flush.
notifyManager.setScheduler(queueMicrotask)

// A wrapper a spec never unmounted keeps its menus, dialogs and timers alive into the next test; unmount after each one. A spec's own
// afterEach must not empty document.body first (nested hooks run before this one): unmounting into an emptied body throws.
enableAutoUnmount(afterEach)
