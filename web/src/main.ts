import { VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia } from 'pinia'
import { createApp, markRaw } from 'vue'
import { createWebHistory, type Router } from 'vue-router'
import App from './app/App.vue'
import { createAppRouter } from './app/router'
import { initTheme } from './shared/lib/theme'
import { queryClient } from './shared/query/client'
import './shared/styles/main.css'

declare module 'pinia' {
  export interface PiniaCustomProperties {
    router?: Router
  }
}

initTheme()

const pinia = createPinia()
const router = createAppRouter(createWebHistory())
pinia.use(({ store }) => {
  store.router = markRaw(router)
})

createApp(App).use(pinia).use(VueQueryPlugin, { queryClient }).use(router).mount('#app')
