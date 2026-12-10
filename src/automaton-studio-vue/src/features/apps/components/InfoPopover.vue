<script lang="ts">
export interface InfoRequest { button: HTMLElement; title: string; text: string }
</script>

<script setup lang="ts">
import { nextTick, ref } from 'vue'
import Popover from 'primevue/popover'

const popover = ref<InstanceType<typeof Popover> | null>(null)
const shown = ref<InfoRequest | null>(null)
let expanded: HTMLElement | null = null
let openButton: HTMLElement | null = null

async function toggle(request: InfoRequest) {
  const closing = openButton === request.button
  close()
  if (closing) return
  openButton = request.button
  await nextTick()
  if (openButton !== request.button) return
  shown.value = request
  popover.value?.show({ currentTarget: request.button } as unknown as Event, request.button)
}

function close() {
  openButton = null
  popover.value?.hide()
}

function onShow() {
  expanded = shown.value?.button ?? null
  expanded?.setAttribute('aria-expanded', 'true')
}

function onHide() {
  expanded?.setAttribute('aria-expanded', 'false')
  if (expanded === openButton) openButton = null
  expanded = null
}

defineExpose({ toggle })
</script>

<template>
  <Popover ref="popover" append-to="body" @show="onShow" @hide="onHide">
    <div v-if="shown" class="info-popup" data-testid="info-popup">
      <div class="info-head">
        <strong class="info-title">{{ shown.title }}</strong>
        <button type="button" class="info-close" aria-label="Close" @click="close"><i class="pi pi-times" aria-hidden="true" /></button>
      </div>
      <p class="info-text">{{ shown.text }}</p>
    </div>
  </Popover>
</template>

<style scoped>
.info-popup { width: min(340px, calc(100vw - 4rem)); }
.info-head { display: flex; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 6px; }
.info-title { font-family: var(--mono, monospace); font-size: 12.5px; overflow-wrap: anywhere; }
.info-close { border: 0; background: none; padding: 0; cursor: pointer; color: var(--p-text-muted-color); flex: none; }
.info-text { margin: 0; font-size: 13px; line-height: 1.5; overflow-wrap: anywhere; }
</style>
