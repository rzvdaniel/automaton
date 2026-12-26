<script setup lang="ts">
import { onMounted, ref } from 'vue'
import SetupGuideSteps from '@/features/home/components/SetupGuideSteps.vue'
import { useSetupGuide } from '@/features/home/composables/useSetupGuide'

const { guide, failed, load, setNotNeeded } = useSetupGuide()
const busy = ref(false)
onMounted(load)

async function change(id: string, notNeeded: boolean) {
  busy.value = true
  try {
    await setNotNeeded(id, notNeeded)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section aria-labelledby="server-setup-title" data-testid="server-setup">
    <h2 id="server-setup-title" class="server-setup-title">Set up your server</h2>
    <p v-if="guide" class="studio-muted">{{ guide.doneCount }} of {{ guide.total }} done</p>
    <p v-if="failed && !guide" class="studio-muted" role="alert">The setup steps could not be loaded.</p>
    <SetupGuideSteps
      v-if="guide"
      :steps="guide.steps"
      :busy="busy"
      @skip="(id) => change(id, true)"
      @undo="(id) => change(id, false)"
    />
  </section>
</template>

<style scoped>
.server-setup-title { margin: 0; font: 600 22px/1.15 var(--display); }
</style>
