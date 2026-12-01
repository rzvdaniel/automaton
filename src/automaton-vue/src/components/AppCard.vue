<script setup lang="ts">
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { coverTone, initialsOf } from '@/composables/appDisplay'

const props = defineProps<{
  kind: 'catalog' | 'live'
  name: string
  authorLine: string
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
  <article class="app-card">
    <img
      v-if="coverUrl"
      :src="coverUrl"
      :alt="`${name} screenshot`"
      class="app-card-cover"
      loading="lazy"
    />
    <div v-else class="app-card-cover bare" :style="{ background: cover }" aria-hidden="true" />
    <div class="app-card-body">
      <div class="app-card-top">
        <img v-if="iconUrl" :src="iconUrl" alt="" class="app-card-icon" loading="lazy" />
        <div v-else class="app-card-icon mark" aria-hidden="true">{{ mark }}</div>
        <span v-if="kind === 'catalog'" class="app-card-pill">{{ category.toLowerCase() }}</span>
        <span v-else class="app-card-live"><span aria-hidden="true" class="dot" />live</span>
      </div>
      <div class="app-card-main">
        <h3 class="app-card-name"><RouterLink :to="detailTo">{{ name }}</RouterLink></h3>
        <span class="app-card-by">{{ authorLine }}</span>
        <p class="app-card-summary">{{ summary }}</p>
      </div>
      <div class="app-card-foot">
        <template v-if="kind === 'catalog'">
          <span class="app-card-licence">{{ licence || 'Licence not stated' }}</span>
          <RouterLink class="app-card-btn" :to="detailTo">View app</RouterLink>
        </template>
        <template v-else>
          <RouterLink class="app-card-details" :to="detailTo">Details</RouterLink>
          <a class="app-card-btn" :href="openUrl" target="_blank" rel="noopener">Open app
            <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M7 17 17 7M9 7h8v8" /></svg>
          </a>
        </template>
      </div>
    </div>
  </article>
</template>

<style scoped>
.app-card {
  display: flex;
  flex-direction: column;
  border: 1px solid var(--line);
  border-radius: 20px;
  background: var(--card, var(--paper));
  overflow: hidden;
}
.app-card-cover {
  display: block;
  width: 100%;
  aspect-ratio: 16 / 9;
  object-fit: cover;
  background: var(--line);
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
.app-card-live {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font: 400 12px var(--mono);
  padding: 3px 10px;
  border-radius: 999px;
  border: 1px solid var(--line);
  color: var(--ok, #1f6b47);
  background: var(--card, var(--paper));
  white-space: nowrap;
}
.app-card-live .dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--ok, #1f8a5b);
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
.app-card-name a {
  color: var(--ink);
  text-decoration: none;
}
.app-card-name a:hover {
  color: var(--brand-ink);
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
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  padding-top: 12px;
  border-top: 1px solid var(--line);
}
.app-card-licence {
  font: 400 12px var(--mono);
  color: var(--soft);
}
.app-card-details {
  font-size: 14px;
  font-weight: 500;
  color: var(--brand-ink);
  text-decoration: none;
}
.app-card-details:hover {
  color: var(--ink);
}
.app-card-btn {
  height: 40px;
  padding: 0 16px;
  display: inline-flex;
  align-items: center;
  gap: 8px;
  border-radius: 9px;
  background: var(--ink);
  color: var(--bg) !important;
  text-decoration: none;
  font-weight: 600;
  font-size: 14px;
  white-space: nowrap;
}
</style>
