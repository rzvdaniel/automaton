<script setup lang="ts">
import { ref } from 'vue'
import Button from 'primevue/button'
import { useRouter } from 'vue-router'
import SetupGuideSteps from './SetupGuideSteps.vue'
import { useSetupGuide } from '../composables/useSetupGuide'

const router = useRouter()
const { guide, shown, setHidden, setNotNeeded } = useSetupGuide()
const busy = ref(false)

async function run(action: () => Promise<void>) {
  busy.value = true
  try {
    await action()
  } finally {
    busy.value = false
  }
}
const left = () => (guide.value ? guide.value.total - guide.value.doneCount : 0)
const nextStep = () => guide.value?.steps.find((step) => step.state === 'open')
</script>

<template>
  <section v-if="guide && shown" aria-labelledby="setup-guide-title" data-testid="setup-guide">
    <div v-if="guide.finished" class="setup-card setup-row" data-testid="setup-finished">
      <div class="setup-grow">
        <h2 id="setup-guide-title" class="setup-title">Your server is set up</h2>
        <p class="setup-soft">This note goes away. The steps stay under Server → Setup.</p>
      </div>
      <Button label="Got it" size="small" class="btn-ink" data-testid="setup-finished-dismiss" @click="run(() => setHidden(true))" />
    </div>

    <div v-else-if="guide.hidden" class="setup-card setup-row setup-slim" data-testid="setup-slim">
      <div class="setup-grow">
        <b id="setup-guide-title">Setup: {{ left() }} {{ left() === 1 ? 'step' : 'steps' }} left</b>
        <p class="setup-soft">Next: {{ nextStep()?.title }}</p>
      </div>
      <Button label="Show steps" size="small" text severity="secondary" data-testid="setup-show" @click="run(() => setHidden(false))" />
      <Button label="Continue" size="small" class="btn-ink" @click="router.push(nextStep()?.actionPath ?? '/setup')" />
    </div>

    <div v-else class="setup-card" data-testid="setup-panel">
      <div class="setup-row">
        <div class="setup-grow">
          <h2 id="setup-guide-title" class="setup-title">Finish setting up your server</h2>
          <p class="setup-soft" data-testid="setup-count">{{ guide.doneCount }} of {{ guide.total }} done</p>
        </div>
        <Button label="Continue setup" size="small" class="btn-ink" data-testid="setup-continue" @click="router.push(nextStep() ? `/setup/${nextStep()!.id}` : '/setup')" />
        <Button label="Hide" size="small" text severity="secondary" :disabled="busy" data-testid="setup-hide" @click="run(() => setHidden(true))" />
      </div>
      <div class="setup-bar"><i :style="{ width: `${(guide.doneCount / guide.total) * 100}%` }"></i></div>
      <SetupGuideSteps
        :steps="guide.steps"
        :busy="busy"
        @skip="(id) => run(() => setNotNeeded(id, true))"
        @undo="(id) => run(() => setNotNeeded(id, false))"
      />
    </div>
  </section>
</template>

<style scoped>
.setup-card { background: var(--paper, var(--surface, #fff)); border: 1px solid var(--line); border-radius: 16px; padding: 20px; }
.setup-slim { padding: 12px 20px; }
.setup-row { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
.setup-grow { flex: 1 1 220px; min-width: 0; }
.setup-title { margin: 0; font: 600 22px/1.15 var(--display); }
.setup-soft { margin: 0; color: var(--ink-soft); font-size: 14px; }
.setup-bar { height: 6px; border-radius: 9px; background: var(--line); overflow: hidden; margin-top: 14px; }
.setup-bar i { display: block; height: 100%; background: var(--signal); }
</style>
