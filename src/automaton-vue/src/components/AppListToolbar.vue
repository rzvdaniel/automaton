<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { splitTopCategories, type CategoryCount } from '@/composables/appDisplay'

// The search box with the category pills on its right, shared by the Catalog
// and Live lists (#2041): All plus the 4 biggest categories as pills, the rest
// in More. A category picked from More shows as a selected pill.
const props = defineProps<{
  search: string
  category: string
  counts: CategoryCount[]
  searchLabel: string
}>()

const emit = defineEmits<{
  (e: 'update:search', value: string): void
  (e: 'update:category', value: string): void
}>()

const moreOpen = ref(false)
const moreWrap = ref<HTMLDivElement | null>(null)

const pills = computed(() => splitTopCategories(props.counts).pills)
const more = computed(() => splitTopCategories(props.counts).more)
// A selected category from More is shown as its own pill, so the choice stays visible.
const extraSelected = computed(() =>
  props.category !== 'All' && !pills.value.includes(props.category) ? props.category : null,
)

function pick(category: string) {
  emit('update:category', category)
  moreOpen.value = false
}

function onDocumentPointerDown(event: PointerEvent) {
  if (moreWrap.value && !moreWrap.value.contains(event.target as Node)) moreOpen.value = false
}

onMounted(() => document.addEventListener('pointerdown', onDocumentPointerDown))
onBeforeUnmount(() => document.removeEventListener('pointerdown', onDocumentPointerDown))
</script>

<template>
  <div class="apps-tools">
    <label class="apps-search">
      <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
      <span class="visually-hidden">{{ searchLabel }}</span>
      <input
        :value="search"
        type="search"
        placeholder="Search apps or creators"
        autocomplete="off"
        @input="emit('update:search', ($event.target as HTMLInputElement).value)"
      />
    </label>
    <div class="apps-pills" role="group" aria-label="Category">
      <button
        v-for="cat in ['All', ...pills]"
        :key="cat"
        type="button"
        class="pill"
        :aria-pressed="cat === category"
        @click="pick(cat)"
      >{{ cat }}</button>
      <button
        v-if="extraSelected"
        type="button"
        class="pill"
        aria-pressed="true"
        @click="pick(extraSelected)"
      >{{ extraSelected }}</button>
      <div v-if="more.length" ref="moreWrap" class="more-wrap">
        <button
          type="button"
          class="more-btn"
          aria-haspopup="listbox"
          :aria-expanded="moreOpen"
          @click="moreOpen = !moreOpen"
          @keydown.escape="moreOpen = false"
        >More<svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="m6 9 6 6 6-6" /></svg></button>
        <ul v-if="moreOpen" class="more-menu" role="listbox" aria-label="More categories">
          <li v-for="cat in more" :key="cat">
            <button
              type="button"
              role="option"
              :aria-selected="cat === category"
              :class="{ on: cat === category }"
              @click="pick(cat)"
            >{{ cat }}</button>
          </li>
        </ul>
      </div>
    </div>
  </div>
</template>

<style scoped>
.apps-tools {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: center;
}
.apps-search {
  flex: 0 1 380px;
  display: flex;
  align-items: center;
  gap: 10px;
  height: 46px;
  padding: 0 16px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--paper);
  color: var(--soft);
}
.apps-search input {
  flex: 1;
  min-width: 0;
  border: 0;
  outline: none;
  background: transparent;
  font: inherit;
  font-size: 16px;
  color: var(--ink);
}
.visually-hidden {
  position: absolute;
  width: 1px;
  height: 1px;
  overflow: hidden;
  clip: rect(0 0 0 0);
}
.apps-pills {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
}
.pill {
  height: 44px;
  padding: 0 16px;
  border-radius: 999px;
  font: inherit;
  font-size: 15px;
  font-weight: 500;
  cursor: pointer;
  border: 1px solid var(--line);
  background: var(--paper);
  color: var(--ink);
}
.pill[aria-pressed="true"] {
  border-color: var(--ink);
  background: var(--ink);
  color: var(--paper);
}
.more-wrap {
  position: relative;
}
.more-btn {
  height: 44px;
  padding: 0 12px 0 14px;
  display: inline-flex;
  align-items: center;
  gap: 6px;
  border-radius: 999px;
  border: 1px dashed var(--more-line, #cfccc3);
  background: transparent;
  color: var(--soft);
  font: inherit;
  font-size: 15px;
  font-weight: 500;
  cursor: pointer;
}
.more-menu {
  position: absolute;
  z-index: 10;
  top: calc(100% + 8px);
  right: 0;
  min-width: 180px;
  margin: 0;
  padding: 6px;
  list-style: none;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--paper);
  box-shadow: 0 12px 32px rgba(23, 24, 28, 0.16);
}
.more-menu button {
  display: block;
  width: 100%;
  text-align: left;
  padding: 9px 12px;
  border: 0;
  border-radius: 8px;
  background: transparent;
  color: var(--ink);
  font: inherit;
  font-size: 15px;
  cursor: pointer;
}
.more-menu button:hover {
  background: var(--panel);
}
.more-menu button.on {
  font-weight: 600;
}
@media (prefers-color-scheme: dark) {
  .more-btn {
    --more-line: #4a4b52;
  }
}
@media (max-width: 700px) {
  .apps-search {
    flex: 1 1 100%;
  }
  .apps-pills {
    flex-wrap: nowrap;
    overflow-x: auto;
    max-width: 100%;
    padding-bottom: 4px;
  }
  .apps-pills > * {
    flex: none;
  }
}
</style>
