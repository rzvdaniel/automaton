import type { RouteRecordRaw } from 'vue-router'

export const settingsRoutes: RouteRecordRaw[] = [
  {
    path: '/settings',
    name: 'settings',
    component: () => import('./views/SettingsView.vue'),
  },
  // The company sign-in callbacks return to these addresses.
  { path: '/account', redirect: to => ({ path: '/settings', hash: '#account', query: to.query }) },
  { path: '/settings/company-sign-in', redirect: to => ({ path: '/settings', hash: '#company', query: to.query }) },
  // API keys, approved agents and the CLI guide now live in Settings.
  { path: '/apikeys', name: 'apikeys', redirect: { path: '/settings', hash: '#keys' } },
  { path: '/downloads', name: 'downloads', redirect: { path: '/settings', hash: '#connect' } },
]
