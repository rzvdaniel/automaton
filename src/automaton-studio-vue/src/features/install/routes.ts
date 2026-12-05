import type { RouteRecordRaw } from 'vue-router'

export const installRoutes: RouteRecordRaw[] = [
  {
    path: '/install',
    name: 'install',
    component: () => import('./views/InstallView.vue'),
    meta: {
      requiresAuth: false,
      layout: 'auth', // Use auth layout (no navigation)
    },
  },
  {
    path: '/install/backup-key',
    name: 'install-backup-key',
    component: () => import('./views/BackupKeyView.vue'),
    meta: { requiresAuth: true, layout: 'auth' },
  },
]
