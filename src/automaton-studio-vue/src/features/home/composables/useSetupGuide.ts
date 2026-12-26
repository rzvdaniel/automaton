import { computed, ref } from 'vue'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { setupGuideService } from '../services/setup-guide.service'
import type { SetupGuide } from '../types/setup-guide.types'

// One answer shared by Home, the menu and the Server tab, so they never disagree.
const guide = ref<SetupGuide | null>(null)
const failed = ref(false)

export function useSetupGuide() {
  const auth = useAuthStore()
  const isSystemAdministrator = computed(() => auth.user?.roles?.includes('SysAdmin') === true)

  async function load() {
    if (!isSystemAdministrator.value) {
      guide.value = null
      return
    }
    try {
      guide.value = await setupGuideService.get()
      failed.value = false
    } catch {
      failed.value = true
    }
  }

  async function setHidden(hidden: boolean) {
    await setupGuideService.setHidden(hidden)
    await load()
  }

  async function setNotNeeded(stepId: string, notNeeded: boolean) {
    await setupGuideService.setNotNeeded(stepId, notNeeded)
    await load()
  }

  const open = computed(() => guide.value !== null && !guide.value.finished)
  // The finished note goes away once it was dismissed.
  const shown = computed(() => guide.value !== null && !(guide.value.finished && guide.value.hidden))
  return { guide, failed, isSystemAdministrator, open, shown, load, setHidden, setNotNeeded }
}
