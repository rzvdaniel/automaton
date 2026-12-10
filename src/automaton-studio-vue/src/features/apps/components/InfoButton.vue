<script setup lang="ts">
import type { InfoRequest } from './InfoPopover.vue'

const props = defineProps<{ title: string; text?: string | null; label: string }>()
const emit = defineEmits<{ open: [request: InfoRequest] }>()

function open(event: Event) {
  emit('open', { button: event.currentTarget as HTMLElement, title: props.title, text: props.text ?? '' })
}
</script>

<template>
  <button v-if="text" type="button" class="info-button" :aria-label="label" aria-expanded="false" data-testid="info-button" @click="open"><i class="pi pi-info-circle" aria-hidden="true" /></button>
</template>

<style scoped>
.info-button { border: 0; background: none; padding: 0; cursor: pointer; line-height: 1; flex: none; }
.info-button .pi { font-size: 0.95rem; color: var(--p-text-muted-color); }
.info-button:hover .pi, .info-button:focus-visible .pi, .info-button[aria-expanded="true"] .pi { color: var(--p-primary-color); }
</style>
