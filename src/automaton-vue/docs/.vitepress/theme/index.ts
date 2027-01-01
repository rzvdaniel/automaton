import { h } from 'vue'
import type { Theme } from 'vitepress'
import DefaultTheme from 'vitepress/theme'
import AudienceTabs from './AudienceTabs.vue'
import CopyForAi from './CopyForAi.vue'

export default {
  extends: DefaultTheme,
  Layout: () => h(DefaultTheme.Layout, null, { 'doc-before': () => h(CopyForAi) }),
  enhanceApp({ app }) {
    app.component('AudienceTabs', AudienceTabs)
  },
} satisfies Theme
