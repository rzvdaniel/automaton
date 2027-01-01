<script setup lang="ts">
import { nextTick, onMounted, onUnmounted, ref } from 'vue'

type Audience = 'human' | 'ai'
const tabs: { id: Audience; label: string }[] = [
  { id: 'human', label: 'For you' },
  { id: 'ai', label: 'For your AI' },
]

const active = ref<Audience>('human')
const root = ref<HTMLElement | null>(null)
const outlineStyle = ref('')

// "On this page" lists every heading, so leave out those of the closed tab.
function updateOutline() {
  const hidden = root.value?.querySelectorAll('.audience-panel.closed :is(h2, h3)[id]') ?? []
  outlineStyle.value = [...hidden].map((heading) => `.outline-link[href="#${heading.id}"]{display:none}`).join('')
}

async function select(audience: Audience) {
  active.value = audience
  await nextTick()
  updateOutline()
}

async function selectWithArrows(audience: Audience) {
  await select(audience)
  root.value?.querySelector<HTMLElement>('[role=tab][aria-selected=true]')?.focus()
}

// A link to a heading in the closed tab opens that tab.
async function openLinkedTab() {
  const target = document.getElementById(decodeURIComponent(location.hash.slice(1)))
  const audience = target?.closest<HTMLElement>('.audience-panel')?.dataset.audience as Audience | undefined
  if (!target || !root.value?.contains(target) || !audience || audience === active.value) return
  await select(audience)
  // VitePress scrolls in the next frame, to where the heading was while hidden; scroll after it.
  requestAnimationFrame(() => requestAnimationFrame(() => target.scrollIntoView()))
}

onMounted(() => {
  updateOutline()
  void openLinkedTab()
  window.addEventListener('hashchange', openLinkedTab)
})
onUnmounted(() => window.removeEventListener('hashchange', openLinkedTab))
</script>

<template>
  <div ref="root" class="audience-tabs">
    <component :is="'style'">{{ outlineStyle }}</component>
    <div role="tablist" aria-label="Who is reading" class="audience-list">
      <button
        v-for="tab in tabs"
        :id="`audience-tab-${tab.id}`"
        :key="tab.id"
        type="button"
        role="tab"
        :aria-selected="active === tab.id"
        :aria-controls="`audience-panel-${tab.id}`"
        :tabindex="active === tab.id ? 0 : -1"
        @click="select(tab.id)"
        @keydown.left.prevent="selectWithArrows(active === 'ai' ? 'human' : 'ai')"
        @keydown.right.prevent="selectWithArrows(active === 'ai' ? 'human' : 'ai')"
      >
        {{ tab.label }}
      </button>
    </div>
    <div
      v-for="tab in tabs"
      :id="`audience-panel-${tab.id}`"
      :key="tab.id"
      role="tabpanel"
      :aria-labelledby="`audience-tab-${tab.id}`"
      :data-audience="tab.id"
      :class="['audience-panel', { closed: active !== tab.id }]"
    >
      <slot :name="tab.id" />
    </div>
  </div>
</template>

<style scoped>
.audience-list {
  display: flex;
  gap: 4px;
  margin: 24px 0;
  border-bottom: 1px solid var(--vp-c-divider);
}
.audience-list button {
  margin-bottom: -1px;
  padding: 10px 16px;
  border-bottom: 2px solid transparent;
  color: var(--vp-c-text-2);
  font-weight: 600;
}
.audience-list button:hover,
.audience-list button[aria-selected='true'] {
  color: var(--vp-c-brand-1);
}
.audience-list button[aria-selected='true'] {
  border-bottom-color: var(--vp-c-brand-1);
}
.audience-panel.closed {
  display: none;
}
.audience-panel :deep(.language-text code) {
  width: auto;
  white-space: pre-wrap;
}
.audience-panel :deep(:is(h2, h3)) {
  scroll-margin-top: 120px;
}
.audience-panel > :deep(h2:first-child) {
  margin-top: 0;
  padding-top: 0;
  border-top: 0;
}
</style>
