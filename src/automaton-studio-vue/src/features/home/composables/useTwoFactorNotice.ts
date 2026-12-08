import { computed, onMounted, ref } from 'vue'
import { authService } from '@/features/auth/services/auth.service'
import { useAuthStore } from '@/features/auth/stores/auth.store'

export function useTwoFactorNotice() {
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

  return { shown, isAdmin, dismiss }
}
