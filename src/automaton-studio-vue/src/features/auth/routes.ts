import type { RouteRecordRaw } from 'vue-router'

export const authRoutes: RouteRecordRaw[] = [
  {
    path: '/cli/authorize',
    name: 'cli-authorize',
    component: () => import('./views/CliAuthorizeView.vue'),
    meta: { layout: 'auth', requiresAuth: true },
  },
  {
    path: '/mcp/authorize',
    name: 'mcp-authorize',
    component: () => import('./views/McpAuthorizeView.vue'),
    meta: { layout: 'auth', requiresAuth: true },
  },
  {
    // Signed-in users whose administrator set their password land here before anything else.
    path: '/change-password',
    name: 'change-password',
    component: () => import('./views/ChangePasswordView.vue'),
    meta: { layout: 'auth', requiresAuth: true },
  },
  {
    path: '/login',
    name: 'login',
    component: () => import('./views/LoginView.vue'),
    meta: { layout: 'auth' },
  },
  // The company sign-in callback returns here; the login page finishes it.
  { path: '/signin', redirect: to => ({ path: '/login', query: to.query }) },
  {
    path: '/two-factor',
    name: 'two-factor',
    component: () => import('./views/TwoFactorChallengeView.vue'),
    meta: { layout: 'auth' },
  },
  {
    path: '/register',
    name: 'register',
    component: () => import('./views/RegisterView.vue'),
    meta: { layout: 'auth' },
  },
  {
    path: '/forgot-password',
    name: 'forgot-password',
    component: () => import('./views/ForgotPasswordView.vue'),
    meta: { layout: 'auth' },
  },
  {
    path: '/reset-password',
    name: 'reset-password',
    component: () => import('./views/ResetPasswordView.vue'),
    meta: { layout: 'auth' },
  },
]
