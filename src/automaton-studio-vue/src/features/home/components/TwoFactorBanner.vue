<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { RouterLink } from 'vue-router'
import Button from 'primevue/button'
import Message from 'primevue/message'
import { authService } from '@/features/auth/services/auth.service'
import { useAuthStore } from '@/features/auth/stores/auth.store'

const auth = useAuthStore()
const enabled = ref<boolean | null>(null)
const dismissed = ref(false)

const storageKey = computed(() => `automaton.twoFactorBanner.dismissed.${auth.user?.id ?? ''}`)
const isAdmin = computed(() => (auth.user?.roles ?? []).some((role) => role === 'Admin' || role === 'SysAdmin'))
const shown = computed(() => enabled.value === false && !dismissed.value)

onMounted(async () => {
  try {
    dismissed.value = localStorage.getItem(storageKey.value) === '1'
  } catch {
    dismissed.value = false
  }
  try {
    enabled.value = await authService.twoFactorEnabled()
  } catch {
    enabled.value = null
  }
})

function dismiss() {
  dismissed.value = true
  try {
    localStorage.setItem(storageKey.value, '1')
  } catch {
    // dismissal stays for this page view only
  }
}
</script>

<template>
  <Message v-if="shown" severity="info" :closable="false" data-testid="two-factor-banner">
    <div class="flex align-items-center justify-content-between w-full gap-3 flex-wrap">
      <div>
        <strong>Protect your account with two-factor</strong>
        <div v-if="isAdmin" data-testid="two-factor-banner-admin">
          Your account can restore, deploy and delete, so a stolen password would cost more.
        </div>
      </div>
      <div class="flex gap-2">
        <RouterLink to="/settings#account" custom v-slot="{ href }">
          <a :href="href" data-testid="two-factor-banner-setup"><Button label="Set up" size="small" as="span" /></a>
        </RouterLink>
        <Button label="Dismiss" size="small" severity="secondary" outlined data-testid="two-factor-banner-dismiss" @click="dismiss" />
      </div>
    </div>
  </Message>
</template>
