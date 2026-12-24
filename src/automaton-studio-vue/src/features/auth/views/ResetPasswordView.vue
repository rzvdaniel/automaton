<script setup lang="ts">
import { computed, ref } from 'vue'
import { onBeforeRouteUpdate, useRoute, useRouter, type RouteLocationNormalizedLoaded } from 'vue-router'
import AuthCard from '../components/AuthCard.vue'
import Password from 'primevue/password'
import Button from 'primevue/button'
import Message from 'primevue/message'
import InputText from 'primevue/inputtext'
import CloudflareTurnstile from '@/shared/components/CloudflareTurnstile.vue'
import { emailedLinkParams } from '@/shared/utils/emailed-link'
import { authService } from '../services/auth.service'
import type { ResetPasswordFormErrors } from '../types/auth.types'

const route = useRoute()
const router = useRouter()

// Email and code from the emailed link
const email = ref('')
const code = ref('')

// Determine if this is creating a new password or resetting
const isCreatingPassword = ref(false)

// Form state
const password = ref('')
const confirmPassword = ref('')
const formErrors = ref<ResetPasswordFormErrors>({})
const submitted = ref(false)
const isLoading = ref(false)
const error = ref<string | null>(null)
const success = ref(false)
const invalidLink = ref(false)
// Set when the server says the link was already used or has expired; the page then offers a new one.
const linkProblem = ref<'used' | 'expired' | 'invalid' | null>(null)
const resendEmail = ref('')
const resendError = ref<string | null>(null)
const resendLoading = ref(false)
const resendSent = ref(false)
const turnstileToken = ref('')
const turnstileRef = ref<InstanceType<typeof CloudflareTurnstile> | null>(null)
const turnstileSiteKey = import.meta.env.VITE_TURNSTILE_SITE_KEY || ''
const turnstileEnabled = import.meta.env.VITE_TURNSTILE_ENABLED === 'true' && !!turnstileSiteKey

const linkProblemMessage = computed(() => {
  if (linkProblem.value === 'used') return 'This link was already used'
  if (linkProblem.value === 'expired') return 'This link has expired'
  return 'This link is no longer valid'
})

function readLink(from: RouteLocationNormalizedLoaded) {
  const link = emailedLinkParams(from)
  const linkEmail = link.get('email')
  const linkCode = link.get('code')

  if (linkEmail !== null && linkCode !== null) {
    email.value = linkEmail
    code.value = linkCode
    resendEmail.value = linkEmail
    isCreatingPassword.value = link.get('create') === 'true'
    invalidLink.value = false
  } else {
    invalidLink.value = true
  }
  linkProblem.value = null
  error.value = null
  success.value = false
  resendSent.value = false
}

readLink(route)
// A second link opened in the same tab differs only after the #, so the page is not loaded again.
onBeforeRouteUpdate(readLink)

// Form validation
function validateForm(): boolean {
  formErrors.value = {}
  let isValid = true

  // Password validation
  if (!password.value) {
    formErrors.value.password = 'Password is required'
    isValid = false
  } else if (password.value.length < 6) {
    formErrors.value.password = 'Password must be at least 6 characters'
    isValid = false
  } else if (!/(?=.*[a-z])(?=.*[A-Z])(?=.*\d)/.test(password.value)) {
    formErrors.value.password = 'Password must contain uppercase, lowercase, and number'
    isValid = false
  }

  // Confirm password validation
  if (!confirmPassword.value) {
    formErrors.value.confirmPassword = 'Please confirm your password'
    isValid = false
  } else if (password.value !== confirmPassword.value) {
    formErrors.value.confirmPassword = 'Passwords do not match'
    isValid = false
  }

  return isValid
}

// Handle form submission
async function handleSubmit() {
  submitted.value = true
  error.value = null

  if (!validateForm()) {
    return
  }

  isLoading.value = true

  try {
    await authService.resetPassword({
      email: email.value,
      password: password.value,
      code: code.value,
    })
    success.value = true
  } catch (err: unknown) {
    const axiosError = err as { response?: { data?: { message?: string; code?: string }; status?: number } }
    const code = axiosError.response?.data?.code
    if (axiosError.response?.status === 400 && code?.startsWith('reset_link_')) {
      const reason = code.slice('reset_link_'.length)
      linkProblem.value = reason === 'used' || reason === 'expired' ? reason : 'invalid'
    } else if (axiosError.response?.status === 400 && axiosError.response.data?.message) {
      // The server rejected the password itself (its rules); the link still works.
      formErrors.value.password = axiosError.response.data.message
    } else if (axiosError.response?.status === 400) {
      error.value = 'Invalid or expired reset link. Please request a new one.'
    } else if (axiosError.response?.data?.message) {
      error.value = axiosError.response.data.message
    } else {
      error.value = 'Failed to reset password. Please try again.'
    }
  } finally {
    isLoading.value = false
  }
}

// Ask for a new link. The answer is the same whether or not the address has an account.
async function handleResend() {
  resendError.value = null
  if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(resendEmail.value)) {
    resendError.value = 'Please enter a valid email address'
    return
  }
  if (turnstileEnabled && !turnstileToken.value) {
    resendError.value = 'Please complete the verification challenge'
    return
  }
  resendLoading.value = true
  try {
    await authService.forgotPassword({ email: resendEmail.value, turnstileToken: turnstileToken.value || undefined })
    resendSent.value = true
  } catch (err: unknown) {
    const axiosError = err as { response?: { data?: { message?: string }; status?: number } }
    if (axiosError.response?.status === 400 && axiosError.response.data?.message) {
      resendError.value = axiosError.response.data.message
      turnstileRef.value?.reset()
      turnstileToken.value = ''
    } else if (!axiosError.response || (axiosError.response.status ?? 0) >= 500) {
      resendError.value = 'We could not send the email right now. Please try again in a moment.'
    } else {
      resendSent.value = true
    }
  } finally {
    resendLoading.value = false
  }
}

// Check if field has error
function hasError(field: keyof ResetPasswordFormErrors): boolean {
  return submitted.value && !!formErrors.value[field]
}

// Navigate to login
function goToLogin() {
  router.push('/login')
}

// Clear error when input changes
function clearError() {
  error.value = null
}
</script>

<template>
  <AuthCard
    :title="linkProblem ? linkProblemMessage : success ? 'Password set successfully' : isCreatingPassword ? 'Create your password' : 'Set new password'"
    :lead="linkProblem ? 'Request a new reset link' : success ? 'Your password has been updated' : isCreatingPassword ? 'Set up a password for your account' : 'Create a new password for your account'"
  >
    <template v-if="invalidLink">
      <Message severity="error" :closable="false" class="mb-4">
        Invalid password reset link. The link may be expired or malformed.
      </Message>
      <div class="auth-form">
        <router-link to="/forgot-password"><Button label="Request New Link" class="auth-primary" /></router-link>
        <router-link to="/login"><Button label="Back to Sign In" class="auth-outline" /></router-link>
      </div>
    </template>

    <template v-else-if="linkProblem">
      <template v-if="resendSent">
        <Message severity="success" :closable="false" class="mb-4">
          If an account with that email exists, we've sent a new reset link.
        </Message>
        <router-link to="/login"><Button label="Back to Sign In" class="auth-outline" /></router-link>
      </template>
      <template v-else>
        <Message severity="error" :closable="false" class="mb-4">
          {{ linkProblemMessage }}. Enter your email and we'll send you a new one.
        </Message>
        <form class="auth-form" @submit.prevent="handleResend">
          <div class="auth-field">
            <label for="resendEmail">Email Address</label>
            <InputText id="resendEmail" v-model="resendEmail" type="email" placeholder="you@example.com" :disabled="resendLoading" />
            <small v-if="resendError" class="text-red-500">{{ resendError }}</small>
          </div>
          <div v-if="turnstileEnabled" class="auth-field">
            <CloudflareTurnstile
              ref="turnstileRef"
              :site-key="turnstileSiteKey"
              @verified="(token: string) => (turnstileToken = token)"
              @expired="turnstileToken = ''"
              @error="turnstileToken = ''"
            />
          </div>
          <Button type="submit" label="Send New Link" class="auth-primary" :loading="resendLoading" :disabled="resendLoading" />
          <div class="auth-center">
            <router-link to="/login" class="auth-link"><i class="pi pi-arrow-left mr-1"></i>Back to Sign In</router-link>
          </div>
        </form>
      </template>
    </template>

    <template v-else-if="success">
      <Message severity="success" :closable="false" class="mb-4">
        {{ isCreatingPassword ? 'Your password has been successfully created.' : 'Your password has been successfully reset.' }}
      </Message>
      <Button label="Sign In" class="auth-primary" @click="goToLogin" />
    </template>

    <template v-else>
      <Message v-if="error" severity="error" :closable="false" class="mb-4">
        {{ error }}
      </Message>

      <form class="auth-form" @submit.prevent="handleSubmit">
        <div class="auth-field">
          <label for="password">New Password</label>
          <Password
            input-id="password"
            v-model="password"
            placeholder="Enter new password"
            toggle-mask
            autocomplete="new-password"
            input-class="w-full"
            :invalid="hasError('password')"
            :disabled="isLoading"
            @input="clearError"
          />
          <small v-if="hasError('password')" class="text-red-500">{{ formErrors.password }}</small>
          <small v-else class="auth-note">Must contain uppercase, lowercase, and number</small>
        </div>

        <div class="auth-field">
          <label for="confirmPassword">Confirm Password</label>
          <Password
            input-id="confirmPassword"
            v-model="confirmPassword"
            placeholder="Confirm new password"
            :feedback="false"
            toggle-mask
            autocomplete="new-password"
            input-class="w-full"
            :invalid="hasError('confirmPassword')"
            :disabled="isLoading"
            @input="clearError"
          />
          <small v-if="hasError('confirmPassword')" class="text-red-500">{{ formErrors.confirmPassword }}</small>
        </div>

        <Button
          type="submit"
          :label="isCreatingPassword ? 'Create Password' : 'Reset Password'"
          class="auth-primary"
          :loading="isLoading"
          :disabled="isLoading"
        />

        <div class="auth-center">
          <router-link to="/login" class="auth-link">
            <i class="pi pi-arrow-left mr-1"></i>
            Back to Sign In
          </router-link>
        </div>
      </form>
    </template>
  </AuthCard>
</template>
