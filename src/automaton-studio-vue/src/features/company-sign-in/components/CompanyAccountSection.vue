<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import { authService } from '@/features/auth/services/auth.service'
import { companySignInService, companyUnavailable, goTo, type CompanyLinkStatus } from '../services/companySignIn.service'

const status = ref<CompanyLinkStatus | null>(null)
const needsCode = ref(false)
const code = ref('')
const busy = ref(false)
const error = ref<string | null>(null)
const outcome = new URLSearchParams(window.location.search).get('company')
const refused = computed(() => outcome === 'refused')
const unavailable = computed(() => outcome === 'unavailable')

onMounted(async () => {
  status.value = await companySignInService.linkStatus()
  if (status.value && !status.value.linked) needsCode.value = await authService.twoFactorEnabled().catch(() => false)
})

async function connect() {
  busy.value = true
  error.value = null
  try {
    goTo(await companySignInService.requestLink(needsCode.value ? code.value.trim() : undefined))
  } catch (err) {
    error.value = (err as { response?: { data?: { error?: string } } })?.response?.data?.error ?? 'Could not connect your work account.'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section v-if="status" class="studio-card" aria-labelledby="company-title" data-testid="company-account">
    <h2 id="company-title" class="card-title">Work account</h2>
    <Message v-if="outcome === 'linked'" severity="success" :closable="false">Your work account is connected.</Message>
    <Message v-if="refused" severity="error" :closable="false">You cannot sign in with company sign-in. Ask your administrator.</Message>
    <Message v-if="unavailable" severity="error" :closable="false" data-testid="company-unavailable">{{ companyUnavailable }}</Message>
    <Message v-if="error" severity="error" :closable="false" data-testid="connect-error">{{ error }}</Message>
    <p v-if="status.linked" class="studio-muted" data-testid="company-linked">Connected. You can sign in with your work account.</p>
    <template v-else>
      <p class="studio-muted">Connect your work account to sign in with it.</p>
      <InputText v-if="needsCode" v-model="code" placeholder="Your 6-digit code" autocomplete="one-time-code" inputmode="numeric" data-testid="link-code" />
      <div><Button label="Connect work account" :loading="busy" :disabled="busy || (needsCode && !code.trim())" data-testid="connect" @click="connect" /></div>
    </template>
  </section>
</template>

<style scoped>
.card-title { margin: 0; font-family: var(--display); font-size: 16px; font-weight: 600; color: var(--ink); }
</style>
