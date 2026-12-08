<script setup lang="ts">
import { onUnmounted, ref } from 'vue'

const props = defineProps<{ command: string; columns?: boolean }>()

type CopyState = 'idle' | 'copied' | 'failed'

const copyState = ref<CopyState>('idle')
let resetTimer: ReturnType<typeof setTimeout> | undefined

const label = () => (copyState.value === 'copied' ? 'Copied' : copyState.value === 'failed' ? 'Copy failed' : 'Click to copy')

const dragThreshold = 4
let pressStart: { x: number; y: number } | undefined
let dragged = false

function onPointerDown(event: PointerEvent) {
  pressStart = { x: event.clientX, y: event.clientY }
  dragged = false
}

function onPointerMove(event: PointerEvent) {
  if (!pressStart) return
  if (Math.hypot(event.clientX - pressStart.x, event.clientY - pressStart.y) > dragThreshold) dragged = true
}

async function copyCommand() {
  pressStart = undefined
  if (dragged) {
    dragged = false
    return
  }
  if (resetTimer) clearTimeout(resetTimer)

  try {
    await navigator.clipboard.writeText(props.command)
    copyState.value = 'copied'
  } catch {
    copyState.value = 'failed'
  }

  resetTimer = setTimeout(() => {
    copyState.value = 'idle'
    resetTimer = undefined
  }, 2000)
}

onUnmounted(() => {
  if (resetTimer) clearTimeout(resetTimer)
})
</script>

<template>
  <button class="copy-command__button" :class="{ 'copy-command__button--columns': columns }" type="button" :data-state="copyState" @pointerdown="onPointerDown" @pointermove="onPointerMove" @click="copyCommand">
    <span class="copy-command__label">
      <i :class="copyState === 'copied' ? 'pi pi-check' : copyState === 'failed' ? 'pi pi-exclamation-circle' : 'pi pi-copy'" aria-hidden="true"></i>
      <span role="status" aria-live="polite">{{ label() }}</span>
    </span>
    <code>{{ command }}</code>
  </button>
</template>

<style scoped>
.copy-command__button {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 6px;
  width: 100%;
  box-sizing: border-box;
  text-align: left;
  border: 1px solid var(--line);
  border-radius: 10px;
  background: var(--panel);
  color: var(--ink);
  padding: 10px 12px;
  font: inherit;
  cursor: copy;
  user-select: text;
}

.copy-command__button:focus-visible {
  outline: 2px solid var(--signal);
  outline-offset: 2px;
}

.copy-command__label {
  align-self: flex-end;
  display: inline-flex;
  align-items: center;
  gap: 5px;
  font-size: 12px;
  font-weight: 600;
  color: var(--ink-soft);
}

.copy-command__button[data-state='failed'] .copy-command__label { color: var(--signal); }

.copy-command__button code {
  min-width: 0;
  max-width: 100%;
  overflow-wrap: anywhere;
  white-space: pre-wrap;
  font-size: 13px;
}
.copy-command__button--columns code { column-count: 2; column-gap: 24px; font-family: var(--mono, monospace); }
</style>
