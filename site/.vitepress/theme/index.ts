import '@fontsource-variable/atkinson-hyperlegible-next'
import '@fontsource-variable/literata'
import DefaultTheme from 'vitepress/theme'
import type { Theme } from 'vitepress'
import LandingPage from './components/LandingPage.vue'
import QuickstartCopyBar from './components/QuickstartCopyBar.vue'
import ShowcaseTabs from './components/ShowcaseTabs.vue'
import './custom.css'
import './landing.css'

export default {
  extends: DefaultTheme,
  enhanceApp({ app }) {
    app.component('LandingPage', LandingPage)
    app.component('QuickstartCopyBar', QuickstartCopyBar)
    app.component('ShowcaseTabs', ShowcaseTabs)
  },
} satisfies Theme
