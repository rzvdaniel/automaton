<script setup lang="ts">
import Button from 'primevue/button'
import { useRouter } from 'vue-router'
import type { SetupGuideStep } from '../types/setup-guide.types'

defineProps<{ steps: SetupGuideStep[]; busy?: boolean }>()
const emit = defineEmits<{ skip: [id: string]; undo: [id: string] }>()
const router = useRouter()
const mark = (step: SetupGuideStep, index: number) => (step.state === 'done' ? '✓' : step.state === 'notNeeded' ? '–' : String(index + 1))
</script>

<template>
  <ul class="setup-steps" data-testid="setup-steps">
    <li v-for="(step, index) in steps" :key="step.id" :data-testid="`setup-step-${step.id}`" :data-state="step.state">
      <span class="setup-dot" :class="{ 'setup-dot--done': step.state === 'done' }" aria-hidden="true">{{ mark(step, index) }}</span>
      <div class="setup-text">
        <b>{{ step.title }}</b>
        <p v-if="step.state === 'open'" class="setup-detail">{{ step.detail }}</p>
      </div>
      <template v-if="step.state === 'open'">
        <Button :label="step.actionLabel" size="small" class="btn-ink" @click="router.push(step.actionPath)" />
        <Button v-if="step.canSkip" label="I don't need this" size="small" text severity="secondary" :disabled="busy" @click="emit('skip', step.id)" />
      </template>
      <template v-else>
        <span class="setup-detail">{{ step.state === 'done' ? 'Done' : 'Not needed' }}</span>
        <Button v-if="step.state === 'notNeeded'" label="Undo" size="small" text severity="secondary" :disabled="busy" @click="emit('undo', step.id)" />
      </template>
    </li>
  </ul>
</template>

<style scoped>
.setup-steps { list-style: none; margin: 14px 0 0; padding: 0; }
.setup-steps li { border-top: 1px solid var(--line); padding: 12px 0; display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
.setup-text { flex: 1 1 200px; min-width: 0; }
.setup-text p { margin: 0; }
.setup-detail { color: var(--ink-soft); font-size: 14px; }
.setup-dot { flex: none; width: 26px; height: 26px; border-radius: 50%; border: 2px solid var(--line); display: grid; place-items: center; font-size: 14px; font-weight: 600; }
.setup-dot--done { background: var(--ok, #1f6b4f); border-color: var(--ok, #1f6b4f); color: var(--paper, #fff); }
</style>
