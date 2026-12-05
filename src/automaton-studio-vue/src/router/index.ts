import { createRouter, createWebHistory } from 'vue-router'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { installService } from '@/features/install/services/install.service'

// Import feature routes
import { authRoutes } from '@/features/auth/routes'
import { homeRoutes } from '@/features/home/routes'
import { appsRoutes } from '@/features/apps/routes'
import { runnersRoutes } from '@/features/runners/routes'
import { peopleRoutes } from '@/features/people/routes'
import { serverRoutes } from '@/features/server/routes'
import { organizationsRoutes } from '@/features/organizations/routes'
import { settingsRoutes } from '@/features/settings/routes'
import { installRoutes } from '@/features/install/routes'
import { adminRoutes } from '@/features/admin/routes'

const router = createRouter({
  history: createWebHistory(import.meta.env.BASE_URL),
  // Links such as /settings#keys open the tab to their section.
  scrollBehavior: (to, _from, saved) => saved ?? (to.hash ? { el: to.hash, behavior: 'smooth', top: 16 } : undefined),
  routes: [
    {
      path: '/terms',
      name: 'terms',
      component: () => import('@/shared/views/TermsView.vue'),
      meta: { requiresAuth: false, layout: 'none' },
    },
    {
      path: '/privacy',
      name: 'privacy',
      component: () => import('@/shared/views/PrivacyView.vue'),
      meta: { requiresAuth: false, layout: 'none' },
    },

    // Home is the start page
    { path: '/', redirect: { name: 'home' } },

    // Auth
    ...authRoutes,

    // Install (no auth required)
    ...installRoutes,

    // Features
    ...homeRoutes,
    ...appsRoutes,
    ...runnersRoutes,
    ...peopleRoutes,
    ...serverRoutes,
    ...organizationsRoutes,
    ...settingsRoutes,
    ...adminRoutes,

    // Unknown paths, including removed pages, show the not-found page
    {
      path: '/:pathMatch(.*)*',
      name: 'not-found',
      component: () => import('@/shared/views/NotFoundView.vue'),
    },
  ],
})

// Navigation guard for authentication and authorization
router.beforeEach(async (to, _from, next) => {
  const authStore = useAuthStore()
  const requiresAuth = to.meta.requiresAuth === true || (to.meta.requiresAuth !== false && to.meta.layout !== 'auth')

  // Public routes must not force auth initialization because a stale token can
  // turn an otherwise anonymous page load into a login redirect.
  if (requiresAuth && !authStore.isInitialized) {
    await authStore.initialize()
  }

  // Check if route requires authentication
  // If route requires auth and user is not authenticated
  if (requiresAuth && !authStore.isAuthenticated) {
    const emailConfirmation =
      typeof to.query.emailConfirmation === 'string' ? to.query.emailConfirmation : undefined

    // Redirect to login with return URL
    next({
      path: '/login',
      query: {
        redirect: to.fullPath,
        ...(emailConfirmation ? { emailConfirmation } : {}),
      },
    })
    return
  }

  // A user whose administrator set their password must choose a new one first; the API refuses everything else.
  const mustChangePassword = authStore.isAuthenticated && authStore.user?.mustChangePassword === true
  if (mustChangePassword && to.name !== 'change-password') {
    next({ name: 'change-password' })
    return
  }
  if (!mustChangePassword && to.name === 'change-password') {
    next({ path: '/' })
    return
  }

  // The backup key page is only for a pending handover; every sign-in asks once (#2194).
  const toBackupKey = to.name === 'install-backup-key'
  if (toBackupKey || (authStore.isAuthenticated && authStore.justSignedIn)) {
    authStore.justSignedIn = false
    const pending = await installService.isBackupKeyPending()
    if (toBackupKey !== pending) {
      next(pending ? { name: 'install-backup-key', query: { next: to.fullPath } } : { path: '/' })
      return
    }
  }

  // If user is authenticated and tries to access auth pages (login/register).
  // Auth-layout pages that need a signed-in user (change-password, mcp-authorize) are not for leaving.
  if (authStore.isAuthenticated && to.meta.layout === 'auth' && to.meta.requiresAuth !== true) {
    // Redirect to the start page
    next({ path: '/' })
    return
  }

  // Check role-based access control
  const requiredRoles = to.meta.requiresRole as string[] | undefined
  if (requiredRoles && authStore.user) {
    const userRoles = authStore.user.roles || []
    const hasRequiredRole = requiredRoles.some(role => userRoles.includes(role))

    if (!hasRequiredRole) {
      // User doesn't have required role - redirect to the start page
      next({ path: '/' })
      return
    }
  }

  next()
})

export default router
