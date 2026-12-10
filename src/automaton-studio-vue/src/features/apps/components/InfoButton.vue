<script setup lang="ts">
import { ref } from 'vue'
import Popover from 'primevue/popover'

defineProps<{ title: string; text?: string | null; label: string }>()
const popover = ref<InstanceType<typeof Popover> | null>(null)
</script>

<template>
  <template v-if="text">
    <button type="button" class="info-button" :aria-label="label" data-testid="info-button" @click="popover?.toggle($event)"><i class="pi pi-info-circle" aria-hidden="true" /></button>
    <Popover ref="popover" append-to="body">
      <div class="info-popup" data-testid="info-popup">
        <strong class="info-title">{{ title }}</strong>
        <p class="info-text">{{ text }}</p>
      </div>
    </Popover>
  </template>
</template>

<style scoped>
.info-button { border: 0; background: none; padding: 0; cursor: pointer; line-height: 1; flex: none; }
.info-button .pi { font-size: 0.95rem; color: var(--p-text-muted-color); }
.info-button:hover .pi, .info-button:focus-visible .pi { color: var(--p-text-color); }
.info-popup { width: min(340px, calc(100vw - 4rem)); }
.info-title { display: block; font-family: var(--mono, monospace); font-size: 12.5px; margin-bottom: 6px; overflow-wrap: anywhere; }
.info-text { margin: 0; font-size: 13px; line-height: 1.5; overflow-wrap: anywhere; }
</style>
