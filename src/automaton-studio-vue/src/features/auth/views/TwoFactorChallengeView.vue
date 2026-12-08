<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import '../auth.css'
import InputText from 'primevue/inputtext'
import Button from 'primevue/button'
import Message from 'primevue/message'
import { useAuth } from '../composables/useAuth'
import { useCodeBox } from '../composables/useCodeBox'
import type { TwoFactorKind } from '../types/auth.types'

const { challenge, isLoading, error, waitMessage, verifyTwoFactor, cancelChallenge } = useAuth()
const route = useRoute()
const router = useRouter()

const code = ref('')
const useRecoveryCode = ref(false)

const kind = computed<TwoFactorKind>(() => (useRecoveryCode.value ? 'recoverycode' : 'totp'))
const canUseRecovery = computed(() => challenge.value?.methods.includes('recoverycode') ?? false)
const redirectTo = computed(() => (typeof route.query.redirect === 'string' ? route.query.redirect : '/'))

const { setBox, focus } = useCodeBox(code, () => !useRecoveryCode.value, () => submit())

onMounted(() => {
  if (!challenge.value) router.replace('/login')
  else void focus()
})

function toggleKind() {
  useRecoveryCode.value = !useRecoveryCode.value
  code.value = ''
  void focus()
}

let inFlight = false

async function submit() {
  if (!code.value.trim() || inFlight) return
  inFlight = true
  try {
    const ok = await verifyTwoFactor(kind.value, code.value.replace(/\s/g, ''), redirectTo.value)
    if (!ok) await focus(true)
  } finally {
    inFlight = false
  }
}

function backToSignIn() {
  cancelChallenge()
  router.replace('/login')
}
</script>

<template>
  <div class="auth-page">
    <main class="auth-card" data-test="two-factor-challenge">
      <h2>{{ useRecoveryCode ? 'Use a recovery code' : 'Enter your code' }}</h2>
      <p class="auth-lead" data-test="two-factor-lead">
        {{ useRecoveryCode ? 'Enter one of the recovery codes you saved. Each works once.' : 'Open your authenticator app and enter the 6-digit code.' }}
      </p>

      <Message v-if="waitMessage" severity="warn" :closable="false" class="mb-4" data-test="two-factor-wait">{{ waitMessage }}</Message>
      <Message v-else-if="error" severity="error" :closable="false" class="mb-4" data-test="two-factor-error">{{ error }}</Message>

      <form class="auth-form" @submit.prevent="submit">
        <div class="auth-field">
          <label for="two-factor-code">{{ useRecoveryCode ? 'Recovery code' : 'Code' }}</label>
          <InputText
            id="two-factor-code"
            v-model="code"
            :inputmode="useRecoveryCode ? 'text' : 'numeric'"
            autocomplete="one-time-code"
            :ref="setBox"
            :disabled="isLoading"
            data-test="two-factor-input"
          />
        </div>
        <Button type="submit" label="Verify" class="auth-primary" :loading="isLoading" :disabled="isLoading || !code.trim()" data-test="two-factor-submit" />
        <div class="auth-center">
          <a v-if="canUseRecovery" href="#" class="auth-link" data-test="two-factor-toggle" @click.prevent="toggleKind">
            {{ useRecoveryCode ? 'Use an authenticator code' : 'Use a recovery code' }}
          </a>
        </div>
        <div class="auth-center">
          <a href="#" class="auth-link" data-test="two-factor-back" @click.prevent="backToSignIn">Back to sign in</a>
        </div>
      </form>
    </main>
  </div>
</template>
