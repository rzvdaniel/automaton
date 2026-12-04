import type { RouteRecordRaw } from 'vue-router'

// One page, three tabs: /server (Automaton), /server/runners and /server/apps.
export const serverRoutes: RouteRecordRaw[] = [
  {
    path: '/server/:tab(runners|apps)?',
    name: 'server',
    component: () => import('./views/ServerView.vue'),
    meta: { title: 'Server' },
  },
]
