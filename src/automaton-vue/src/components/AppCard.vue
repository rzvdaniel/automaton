<script setup lang="ts">
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { coverTone, initialsOf } from '@/composables/appDisplay'

// One card, one link: the whole card opens the app page (#2041). Catalog cards
// show the overlapping icon, a two-line summary and the licence; live cards
// follow the original store tile (thumbnail, name with an "Open to use" pill,
// three-line summary, "Creator · Category").
const props = defineProps<{
  kind: 'catalog' | 'live'
  name: string
  author: string
  summary: string
  iconUrl: string | null
  coverUrl: string | null
  category: string
  detailTo: string
  licence?: string
  openUrl?: string
}>()

const mark = computed(() => initialsOf(props.name))
const cover = computed(() => coverTone(props.category))
</script>

<template>
  <RouterLink :to="detailTo" class="app-card" :class="`is-${kind}`">
    <img
      v-if="coverUrl"
      :src="coverUrl"
      :alt="`${name} screenshot`"
      class="app-card-cover"
      loading="lazy"
    />
    <div v-else class="app-card-cover bare" :style="{ background: cover }" aria-hidden="true" />
    <div v-if="kind === 'catalog'" class="app-card-body">
      <div class="app-card-top">
        <img v-if="iconUrl" :src="iconUrl" alt="" class="app-card-icon" loading="lazy" />
        <div v-else class="app-card-icon mark" aria-hidden="true">{{ mark }}</div>
        <span class="app-card-pill">{{ category.toLowerCase() }}</span>
      </div>
      <div class="app-card-main">
        <h3 class="app-card-name">{{ name }}</h3>
        <span class="app-card-by">by {{ author }}</span>
        <p class="app-card-summary">{{ summary }}</p>
      </div>
      <div class="app-card-foot">
        <span class="app-card-licence">{{ licence || 'Licence not stated' }}</span>
      </div>
    </div>
    <div v-else class="app-card-live-body">
      <div class="app-card-live-row">
        <h3 class="app-card-live-name">{{ name }}</h3>
        <span v-if="openUrl" class="app-card-open">Open to use</span>
      </div>
      <p class="app-card-live-summary">{{ summary }}</p>
      <span class="app-card-live-meta">{{ author }} · {{ category }}</span>
    </div>
  </RouterLink>
</template>

<style scoped>
.app-card {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--line);
  border-radius: 20px;
  background: var(--card, var(--paper));
  overflow: hidden;
  color: var(--ink);
  text-decoration: none;
}
.app-card:hover {
  border-color: var(--signal);
}
.app-card-cover {
  display: block;
  width: 100%;
  aspect-ratio: 16 / 9;
  object-fit: cover;
  background: var(--line);
}
.is-live .app-card-cover {
  aspect-ratio: auto;
  height: 164px;
}
.app-card-body {
  display: flex;
  flex-direction: column;
  gap: 12px;
  padding: 0 22px 22px;
  flex: 1;
}
.app-card-top {
  display: flex;
  align-items: flex-end;
  justify-content: space-between;
  gap: 12px;
  margin-top: -32px;
}
.app-card-icon {
  width: 72px;
  height: 72px;
  flex: none;
  border-radius: 18px;
  object-fit: cover;
  border: 4px solid var(--card, var(--paper));
  box-shadow: 0 4px 14px rgba(23, 24, 28, 0.12);
}
.app-card-icon.mark {
  background: var(--brand-wash);
  color: var(--brand-ink);
  display: flex;
  align-items: center;
  justify-content: center;
  font: 500 20px var(--mono);
}
.app-card-pill {
  font: 400 12px var(--mono);
  padding: 3px 10px;
  border-radius: 999px;
  border: 1px solid var(--line);
  color: var(--soft);
  background: var(--card, var(--paper));
  white-space: nowrap;
}
.app-card-main {
  display: flex;
  flex-direction: column;
  gap: 4px;
  flex: 1;
}
.app-card-name {
  margin: 0;
  font: 700 21px var(--display);
}
.app-card-by {
  font-size: 14px;
  color: var(--soft);
}
.app-card-summary {
  margin: 6px 0 0;
  font-size: 15.5px;
  line-height: 1.5;
  color: var(--soft);
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}
.app-card-foot {
  padding-top: 12px;
  border-top: 1px solid var(--line);
}
.app-card-licence {
  font: 400 12px var(--mono);
  color: var(--soft);
}
.is-live {
  border-radius: 16px;
}
.app-card-live-body {
  display: flex;
  flex-direction: column;
  gap: 8px;
  padding: 16px 18px 18px;
  flex: 1;
}
.app-card-live-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}
.app-card-live-name {
  margin: 0;
  font-family: var(--body);
  font-weight: 600;
  font-size: 20px;
  overflow-wrap: anywhere;
}
.app-card-open {
  flex: none;
  font: 500 11.5px var(--mono);
  color: var(--open-ink, #1f6b47);
  border: 1px solid var(--ok, #1f8a5b);
  border-radius: 999px;
  padding: 2px 9px;
  white-space: nowrap;
}
.app-card-live-summary {
  margin: 0;
  font-size: 16px;
  line-height: 1.5;
  color: var(--soft);
  display: -webkit-box;
  -webkit-line-clamp: 3;
  -webkit-box-orient: vertical;
  overflow: hidden;
}
.app-card-live-meta {
  font: 400 13px var(--mono);
  color: var(--meta-ink, #3d3e45);
}
@media (prefers-color-scheme: dark) {
  .app-card-open {
    --open-ink: #7fd6a4;
  }
  .app-card-live-meta {
    --meta-ink: var(--ink-soft);
  }
}
</style>
