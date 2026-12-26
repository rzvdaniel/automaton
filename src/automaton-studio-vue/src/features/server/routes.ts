import type { RouteRecordRaw } from 'vue-router'

export const serverRoutes: RouteRecordRaw[] = [
  {
    path: '/server/:tab(runners|apps|setup)?',
    name: 'server',
    component: () => import('./views/ServerView.vue'),
    meta: { title: 'Server' },
  },
  {
    path: '/setup/:step?',
    name: 'setup-guide',
    component: () => import('@/features/home/views/SetupGuideView.vue'),
    meta: { title: 'Set up your server', requiresRole: ['SysAdmin'] },
  },
]
