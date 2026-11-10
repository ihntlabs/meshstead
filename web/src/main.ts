import { createPinia } from 'pinia'
import { createApp } from 'vue'
import { createWebHistory } from 'vue-router'
import App from './app/App.vue'
import { createAppRouter } from './app/router'
import './shared/styles/main.css'

createApp(App).use(createPinia()).use(createAppRouter(createWebHistory())).mount('#app')
