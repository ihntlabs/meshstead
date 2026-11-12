import type { InjectionKey } from 'vue'

/** Opens the phone's navigation drawer. Provided by AppShell; absent outside it. */
export const openNavKey: InjectionKey<() => void> = Symbol('openNav')
