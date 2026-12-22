/**
 * Axios instance configuration with JWT interceptors
 * - Adds Authorization header to all authenticated requests
 * - Handles token refresh on 401 responses
 */
import axios, { type AxiosError, type InternalAxiosRequestConfig } from 'axios'

// Logout callback - will be set by the app
let onUnauthorized: (() => void) | null = null
let accessToken: string | null = null

// Create axios instance
const apiClient = axios.create({
  baseURL: import.meta.env.VITE_API_BASE_URL,
  timeout: 30000,
  withCredentials: true,
  headers: {
    'Content-Type': 'application/json',
  },
})

/**
 * Set callback to handle unauthorized access (401 after failed refresh)
 * This allows the app to handle logout via router instead of window.location
 */
export const setUnauthorizedCallback = (callback: () => void): void => {
  onUnauthorized = callback
}

// Token storage helpers
export const tokenStorage = {
  getAccessToken: (): string | null => accessToken,
  setAccessToken: (token: string | null): void => {
    accessToken = token
  },
  clearTokens: (): void => {
    accessToken = null
  },
}

// Tabs share one refresh token that is replaced on every use, so all renewals of the browser go through this lock.
const REFRESH_LOCK = 'automaton-studio-session-refresh'
const RETRY_WAITS_MS = [1000, 3000]
let refreshing: Promise<{ accessToken: string }> | null = null

const tokenUrl = (action: string) =>
  `${(import.meta.env.VITE_API_BASE_URL || window.location.origin).replace(/\/$/, '')}/api/Token/${action}`
const statusOf = (error: unknown) => (error as AxiosError | undefined)?.response?.status
/** Only the API's own refusal ends a sign-in; no network, a restart of the server or a rate limit does not. */
const isRefused = (error: unknown) => statusOf(error) === 401 || statusOf(error) === 403

async function requestRefresh(): Promise<{ accessToken: string }> {
  for (let attempt = 0; ; attempt++) {
    try {
      const { data } = await axios.post(
        tokenUrl('RefreshAccessToken'),
        {},
        { withCredentials: true, headers: { 'Content-Type': 'application/json' }, timeout: 30000 },
      )
      tokenStorage.setAccessToken(data.accessToken)
      return data
    } catch (error) {
      // A refusal is asked once more: another tab may have replaced the cookie while this request was on its way.
      const wait = isRefused(error) ? (attempt === 0 ? 500 : undefined) : RETRY_WAITS_MS[attempt]
      if (wait === undefined) throw error
      await new Promise((resolve) => setTimeout(resolve, wait))
    }
  }
}

async function inTurn(): Promise<{ accessToken: string }> {
  if (!navigator.locks) return requestRefresh()
  return await navigator.locks.request(REFRESH_LOCK, async () => await requestRefresh())
}

/** Signs out after a renewal in any tab has finished, so the sign-in that ends is the current one. */
export async function endSession(): Promise<void> {
  const signOut = async () => {
    await axios.post(tokenUrl('Logout'), {}, { withCredentials: true })
  }
  if (!navigator.locks) return signOut()
  let started = false
  try {
    await navigator.locks.request(REFRESH_LOCK, { signal: AbortSignal.timeout(5000) }, async () => {
      started = true
      await signOut()
    })
  } catch (error) {
    if (started) throw error
    await signOut()
  }
}

/** Renews the Studio sign-in; every caller in this tab shares one request, and tabs take turns. */
export function refreshSession(): Promise<{ accessToken: string }> {
  refreshing ??= inTurn().finally(() => {
    refreshing = null
  })
  return refreshing
}

// Request interceptor - Add JWT token to requests
apiClient.interceptors.request.use(
  (config: InternalAxiosRequestConfig) => {
    const token = tokenStorage.getAccessToken()
    if (token && config.headers) {
      config.headers.Authorization = `Bearer ${token}`
    }
    return config
  },
  (error) => Promise.reject(error),
)

// Response interceptor - Handle 401 and refresh token
apiClient.interceptors.response.use(
  (response) => response,
  async (error: AxiosError) => {
    const originalRequest = error.config as InternalAxiosRequestConfig & { _retry?: boolean }

    // The API holds a user whose administrator set their password to the password change.
    const code = (error.response?.data as { code?: string } | undefined)?.code
    if (error.response?.status === 403 && code === 'password_change_required') {
      const target = `${import.meta.env.BASE_URL.replace(/\/$/, '')}/change-password`
      if (window.location.pathname !== target) window.location.assign(target)
      return Promise.reject(error)
    }

    // If error is 401 and we haven't already tried to refresh
    if (error.response?.status === 401 && !originalRequest._retry) {
      // Don't try to refresh if we're on auth routes
      const isAuthRoute =
        originalRequest.url?.includes('/Account/LoginUser') ||
        originalRequest.url?.includes('/Account/RegisterUser') ||
        originalRequest.url?.includes('/Token/RefreshAccessToken') ||
        originalRequest.url?.includes('/Token/Logout') ||
        originalRequest.url?.includes('/Token/RevokeRefreshToken') ||
        (originalRequest.url?.includes('/Account/two-factor') && originalRequest.method !== 'get')

      if (isAuthRoute) {
        return Promise.reject(error)
      }

      originalRequest._retry = true
      try {
        const { accessToken } = await refreshSession()
        if (originalRequest.headers) originalRequest.headers.Authorization = `Bearer ${accessToken}`
      } catch (refreshError) {
        if (isRefused(refreshError)) {
          tokenStorage.clearTokens()
          // Use callback instead of window.location to avoid page reload
          onUnauthorized?.()
        }
        return Promise.reject(refreshError)
      }
      return apiClient(originalRequest)
    }

    return Promise.reject(error)
  },
)

export default apiClient
