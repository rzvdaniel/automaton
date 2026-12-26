import type { RouteRecordRaw } from 'vue-router'

// One page, four tabs: /server (Automaton), /server/runners, /server/apps and /server/setup.
export const serverRoutes: RouteRecordRaw[] = [
  {
    path: '/server/:tab(runners|apps|setup)?',
    name: 'server',
    component: () => import('./views/ServerView.vue'),
    meta: { title: 'Server' },
  },
]
