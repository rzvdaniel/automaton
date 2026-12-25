/**
 * Auth Pinia store
 * Manages authentication state, user data, and tokens
 */
import { defineStore } from 'pinia'
import { ref, computed } from 'vue'
import { authService } from '../services/auth.service'
import { companySignInService } from '@/features/company-sign-in/services/companySignIn.service'
import { useUserSettings } from '@/shared/composables/useUserSettings'
import type { User, LoginRequest, LoginResponse, RegisterRequest, TwoFactorKind } from '../types/auth.types'

export const useAuthStore = defineStore('auth', () => {
  // State
  const user = ref<User | null>(null)
  const accessToken = ref<string | null>(authService.getStoredAccessToken())
  const isLoading = ref(false)
  const error = ref<string | null>(null)
  const isInitialized = ref(false)
  const justSignedIn = ref(false)
  const challenge = ref<{ token: string; methods: TwoFactorKind[] } | null>(null)
  const waitMessage = ref<string | null>(null)

  // Computed
  const isAuthenticated = computed(() => !!accessToken.value && !!user.value)
  const userName = computed(() => user.value?.name ?? '')
  const userEmail = computed(() => user.value?.email ?? '')
  const userId = computed(() => user.value?.id ?? '')
  const publicUsername = computed(() => user.value?.publicUsername ?? '')
  const isEmailConfirmed = computed(() => user.value?.emailConfirmed ?? false)

  // Actions
  async function login(request: LoginRequest): Promise<'signedIn' | 'challenge'> {
    return signInWith(() => authService.login(request))
  }

  const companyRefusal = 'You cannot sign in with company sign-in. Ask your administrator.'

  async function companySignIn(): Promise<'signedIn' | 'challenge'> {
    return signInWith(() => companySignInService.exchange(), companyRefusal)
  }

  async function signInWith(attempt: () => Promise<LoginResponse>, refusal?: string): Promise<'signedIn' | 'challenge'> {
    isLoading.value = true
    error.value = null
    challenge.value = null

    try {
      const response = await attempt()
      if (response.status === 'challenge') {
        challenge.value = { token: response.challenge, methods: response.methods }
        return 'challenge'
      }
      await completeSignIn(response.accessToken)
      return 'signedIn'
    } catch (err: unknown) {
      const errorMessage = refusal ?? getErrorMessage(err)
      error.value = errorMessage
      throw new Error(errorMessage)
    } finally {
      isLoading.value = false
    }
  }

  async function completeSignIn(token: string): Promise<void> {
    accessToken.value = token
    justSignedIn.value = true
    challenge.value = null
    await fetchUserProfile()
    const { initializeSettings } = useUserSettings()
    await initializeSettings()
  }

  async function verifyTwoFactor(kind: TwoFactorKind, code: string): Promise<boolean> {
    if (!challenge.value) return false
    isLoading.value = true
    error.value = null
    waitMessage.value = null

    try {
      const token = await authService.verifyTwoFactor(challenge.value.token, kind, code)
      await completeSignIn(token.accessToken)
      return true
    } catch (err: unknown) {
      const status = (err as { response?: { status?: number } })?.response?.status
      if (status === 429) {
        waitMessage.value = 'Too many wrong codes. Wait a moment and try again. A recovery code still works.'
      } else {
        error.value = status === 401 ? 'Code not accepted.' : getErrorMessage(err)
      }
      return false
    } finally {
      isLoading.value = false
    }
  }

  function cancelChallenge(): void {
    challenge.value = null
    error.value = null
    waitMessage.value = null
  }

  async function register(request: RegisterRequest): Promise<void> {
    isLoading.value = true
    error.value = null

    try {
      await authService.register(request)
    } catch (err: unknown) {
      const errorMessage = getErrorMessage(err)
      error.value = errorMessage
      throw new Error(errorMessage)
    } finally {
      isLoading.value = false
    }
  }

  async function completeExternalLogin(token: { accessToken: string }): Promise<void> {
    accessToken.value = token.accessToken
    error.value = null
    justSignedIn.value = true

    await fetchUserProfile()

    const { initializeSettings } = useUserSettings()
    await initializeSettings()
  }

  async function fetchUserProfile(): Promise<void> {
    if (!accessToken.value) return

    try {
      user.value = await authService.getUserProfile()
    } catch (err: unknown) {
      // If profile fetch fails, user might not be authenticated
      console.error('Failed to fetch user profile:', err)
      user.value = null
    }
  }

  async function resendConfirmation(): Promise<void> {
    await authService.resendConfirmation()
  }

  async function initialize(): Promise<void> {
    if (isInitialized.value) return

    // Check if we have a stored token
    if (authService.hasStoredToken()) {
      accessToken.value = authService.getStoredAccessToken()

      // Try to fetch user profile to validate token
      try {
        await fetchUserProfile()

        // Initialize user settings from server after successful auth check
        const { initializeSettings } = useUserSettings()
        await initializeSettings()
      } catch {
        // Token might be invalid, clear it
        logout()
      }
    } else {
      try {
        const token = await authService.restoreSession()
        accessToken.value = token.accessToken
        await fetchUserProfile()

        const { initializeSettings } = useUserSettings()
        await initializeSettings()
      } catch {
        // No valid refresh cookie present.
      }
    }

    isInitialized.value = true
  }

  async function logout(): Promise<void> {
    await authService.logout()
    justSignedIn.value = false
    user.value = null
    accessToken.value = null
    error.value = null

    // Reset user settings to defaults on logout
    const { resetSettings } = useUserSettings()
    resetSettings()
  }

  function clearError(): void {
    error.value = null
  }

  function setPublicUsername(newPublicUsername: string): void {
    if (user.value) {
      user.value.publicUsername = newPublicUsername
    }
  }

  // Helper to extract error message
  function getErrorMessage(err: unknown): string {
    if (err && typeof err === 'object') {
      // Check for Axios error response
      const axiosError = err as { response?: { data?: { message?: string; title?: string }; status?: number } }
      if (axiosError.response?.data?.message) {
        return axiosError.response.data.message
      }
      if (axiosError.response?.data?.title) {
        return axiosError.response.data.title
      }
      if (axiosError.response?.status === 401) {
        return 'Invalid email or password'
      }
      if (axiosError.response?.status === 400) {
        return 'Invalid request. Please check your input.'
      }
      if (axiosError.response?.status === 404) {
        return 'Registration is currently disabled.'
      }
      // Check for standard Error
      if ('message' in err && typeof (err as Error).message === 'string') {
        return (err as Error).message
      }
    }
    return 'An unexpected error occurred'
  }

  return {
    // State
    user,
    accessToken,
    isLoading,
    error,
    isInitialized,
    justSignedIn,
    challenge,
    waitMessage,
    // Computed
    isAuthenticated,
    userName,
    userEmail,
    userId,
    publicUsername,
    isEmailConfirmed,
    // Actions
    login,
    companySignIn,
    verifyTwoFactor,
    cancelChallenge,
    register,
    completeExternalLogin,
    logout,
    initialize,
    fetchUserProfile,
    resendConfirmation,
    clearError,
    setPublicUsername,
  }
})
