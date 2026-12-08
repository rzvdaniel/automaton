/**
 * Auth service for API calls
 * Connects to ASP.NET backend endpoints
 */
import apiClient, { tokenStorage } from '@/shared/services/api/axios-instance'
import axios from 'axios'
import type {
  LoginRequest,
  RegisterRequest,
  ForgotPasswordRequest,
  ResetPasswordRequest,
  ChangePasswordRequest,
  JsonWebToken,
  LoginResponse,
  TwoFactorKind,
  TwoFactorEnrolmentStart,
  User,
} from '../types/auth.types'

class AuthService {
  private getApiBaseUrl(): string {
    return (import.meta.env.VITE_API_BASE_URL || window.location.origin).replace(/\/$/, '')
  }

  /**
   * Login user with email and password
   * POST /api/Account/LoginUser
   */
  async login(request: LoginRequest): Promise<LoginResponse> {
    const { data } = await apiClient.post<LoginResponse>('/api/Account/LoginUser', request)
    if (data.status !== 'challenge') {
      // Store access token in memory only. Refresh token is held in an HttpOnly cookie.
      tokenStorage.setAccessToken(data.accessToken)
    }
    return data
  }

  /** POST /api/Account/two-factor: 401 for a wrong code, 429 while the user must wait. */
  async verifyTwoFactor(challenge: string, kind: TwoFactorKind, code: string): Promise<JsonWebToken> {
    const { data } = await apiClient.post<JsonWebToken>('/api/Account/two-factor', { challenge, kind, code })
    tokenStorage.setAccessToken(data.accessToken)
    return data
  }

  async twoFactorEnabled(): Promise<boolean> {
    const { data } = await apiClient.get<{ enabled: boolean }>('/api/Account/two-factor')
    return data.enabled
  }

  async startTwoFactorEnrolment(): Promise<TwoFactorEnrolmentStart> {
    const { data } = await apiClient.post<TwoFactorEnrolmentStart>('/api/Account/two-factor/enrol')
    return data
  }

  async confirmTwoFactorEnrolment(code: string): Promise<string[]> {
    const { data } = await apiClient.post<{ recoveryCodes: string[] }>('/api/Account/two-factor/enrol/confirm', { code })
    return data.recoveryCodes
  }

  async regenerateRecoveryCodes(code: string): Promise<string[]> {
    const { data } = await apiClient.post<{ recoveryCodes: string[] }>('/api/Account/two-factor/recovery-codes', { code })
    return data.recoveryCodes
  }

  async disableTwoFactor(code: string): Promise<void> {
    await apiClient.post('/api/Account/two-factor/disable', { code })
  }

  /**
   * Register a new user
   * POST /api/Account/RegisterUser
   */
  async registrationStatus(): Promise<{ enabled: boolean; message: string | null }> {
    const { data } = await apiClient.get<{ enabled: boolean; message: string | null }>(
      '/api/Account/RegistrationStatus',
    )
    return data
  }

  async register(request: RegisterRequest): Promise<string> {
    const { data } = await apiClient.post<string>('/api/Account/RegisterUser', request)
    return data
  }

  /**
   * Refresh access token
   * POST /api/Token/RefreshAccessToken
   */
  async refreshToken(): Promise<JsonWebToken> {
    const { data } = await apiClient.post<JsonWebToken>('/api/Token/RefreshAccessToken', {})

    // Store access token in memory only. Refresh token is rotated in an HttpOnly cookie.
    tokenStorage.setAccessToken(data.accessToken)

    return data
  }

  /**
   * Get current user profile
   * GET /api/User/GetUserProfile
   */
  async getUserProfile(): Promise<User> {
    const { data } = await apiClient.get<User>('/api/User/GetUserProfile')
    return data
  }

  async resendConfirmation(): Promise<void> {
    await apiClient.post('/api/Account/ResendConfirmation')
  }

  /**
   * Logout - clear stored tokens
   */
  async logout(): Promise<void> {
    try {
      await axios.post(`${this.getApiBaseUrl()}/api/Token/Logout`, {}, { withCredentials: true })
    } catch {
      // Best effort - still clear local auth state even if revocation request fails.
    }

    tokenStorage.clearTokens()
  }

  storeAccessToken(accessToken: string): void {
    tokenStorage.setAccessToken(accessToken)
  }

  /**
   * Check if user has a stored token
   */
  hasStoredToken(): boolean {
    return !!tokenStorage.getAccessToken()
  }

  /**
   * Get stored access token
   */
  getStoredAccessToken(): string | null {
    return tokenStorage.getAccessToken()
  }

  async restoreSession(): Promise<JsonWebToken> {
    return this.refreshToken()
  }

  /**
   * Check if a public username is available
   * GET /api/Account/IsPublicUsernameAvailable/{publicUsername}
   */
  async checkPublicUsernameAvailable(publicUsername: string): Promise<boolean> {
    const { data } = await apiClient.get<boolean>(`/api/Account/IsPublicUsernameAvailable/${publicUsername}`)
    return data
  }

  /**
   * Update public username
   * PUT /api/Account/UpdatePublicUsername
   */
  async updatePublicUsername(publicUsername: string): Promise<void> {
    await apiClient.put('/api/Account/UpdatePublicUsername', {
      newPublicUsername: publicUsername,
    })
  }

  /**
   * Request password reset email
   * POST /api/Account/ForgotUserPassword
   */
  async forgotPassword(request: ForgotPasswordRequest): Promise<void> {
    await apiClient.post('/api/Account/ForgotUserPassword', request)
  }

  /**
   * Reset password with code from email
   * POST /api/Account/ResetUserPassword
   */
  async resetPassword(request: ResetPasswordRequest): Promise<void> {
    await apiClient.post('/api/Account/ResetUserPassword', request)
  }

  /**
   * Change password for authenticated user
   * PUT /api/Account/UpdateUserPassword
   */
  async changePassword(request: ChangePasswordRequest): Promise<void> {
    await apiClient.put('/api/Account/UpdateUserPassword', request)
  }
}

export const authService = new AuthService()
