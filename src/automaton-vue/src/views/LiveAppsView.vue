<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import AppCard from '@/components/AppCard.vue'
import AppListToolbar from '@/components/AppListToolbar.vue'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { matchesLiveSearch, useLiveApps } from '@/composables/useLiveApps'
import { useShowMore } from '@/composables/useShowMore'
import type { CategoryCount } from '@/composables/appDisplay'
import '@/assets/site-b.css'

// The server's own name for the headline; the prerendered page says automaton.monster.
const host = typeof window === 'undefined' ? 'automaton.monster' : window.location.hostname
const publishDocsUrl = 'https://automaton.monster/docs/cli#list-in-the-app-store-and-install-from-a-catalog'

const { apps, loading, error, load } = useLiveApps()
const category = ref('All')
const search = ref('')
const counts = computed<CategoryCount[]>(() => {
  const byName = new Map<string, number>()
  for (const app of apps.value) byName.set(app.category, (byName.get(app.category) ?? 0) + 1)
  return [...byName].map(([name, count]) => ({ name, count }))
})
const filtered = computed(() =>
  apps.value.filter((a) => (category.value === 'All' || a.category === category.value) && matchesLiveSearch(a, search.value)),
)
const { visible, hasMore, showMore, reset } = useShowMore(filtered)
const countLabel = computed(() => `${filtered.value.length} ${filtered.value.length === 1 ? 'app' : 'apps'}`)
watch([search, category], reset)
onMounted(() => void load())
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main class="live-main">
      <header class="list-hero">
        <div class="wrap">
          <p class="list-eyebrow">Public apps · this server</p>
          <h1>Apps running on <span class="accent-host">{{ host }}</span></h1>
          <p class="list-lede">Open any of them in your browser. Every one runs on this server, and you can run the same apps on your own.</p>
        </div>
      </header>
      <section class="list-body">
        <div class="wrap apps-wrap">
          <AppListToolbar v-model:search="search" v-model:category="category" :counts="counts" search-label="Search live apps" />
          <p v-if="loading" class="soft">Reading the live apps…</p>
          <p v-else-if="error" class="soft">The live apps could not be read right now. Try again in a moment.</p>
          <p v-else-if="apps.length === 0" class="soft">No app is published yet.</p>
          <template v-else>
            <p class="apps-count">{{ countLabel }}</p>
            <p v-if="visible.length === 0" class="soft">No app matches that search.</p>
            <div v-else class="app-grid">
              <AppCard
                v-for="app in visible"
                :key="app.id"
                kind="live"
                :name="app.name"
                :author="app.author"
                :summary="app.summary"
                :icon-url="null"
                :cover-url="app.icon || app.screenshots[0] || null"
                :category="app.category"
                :detail-to="`/live/${app.slug}`"
                :open-url="app.openUrl"
              />
            </div>
            <div v-if="hasMore" class="show-more-row">
              <button class="btn" type="button" @click="showMore">Show more</button>
            </div>
          </template>
          <div class="want-band">
            <p><b>Want your app here?</b> Publish it from Studio, the CLI or a coding agent.</p>
            <a class="btn" :href="publishDocsUrl" target="_blank" rel="noopener">How publishing works</a>
          </div>
        </div>
      </section>
    </main>
    <BFooter />
  </div>
</template>

<style scoped>
.live-main {
  background: var(--panel);
}
.list-hero .wrap {
  display: flex;
  flex-direction: column;
  gap: 22px;
  padding-block: 48px 8px;
}
.list-eyebrow {
  margin: 0;
  font-size: 13px;
  font-weight: 600;
  letter-spacing: 0.14em;
  text-transform: uppercase;
  color: var(--brand-ink);
}
.list-hero h1 {
  margin: 0;
  font-family: var(--display);
  font-weight: 800;
  font-size: clamp(2.4rem, 6vw, 60px);
  line-height: 1.02;
  letter-spacing: -0.03em;
  overflow-wrap: anywhere;
}
.accent-host {
  color: var(--brand-ink);
}
.list-lede {
  margin: 0;
  max-width: 580px;
  font-size: 19px;
  line-height: 1.5;
  color: var(--lede-ink, #3d3e45);
}
.list-body {
  padding-block: 28px 88px;
}
.apps-wrap {
  display: flex;
  flex-direction: column;
  gap: 28px;
}
.apps-count {
  margin: 0;
  font-size: 13px;
  font-weight: 600;
  letter-spacing: 0.14em;
  text-transform: uppercase;
  color: var(--lede-ink, #3d3e45);
}
.app-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(290px, 1fr));
  gap: 20px;
}
.show-more-row {
  display: flex;
  justify-content: center;
  padding-top: 8px;
}
.want-band {
  margin-top: 20px;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 22px 24px;
  border: 1px dashed var(--want-line, #d6d3ca);
  border-radius: 16px;
  background: var(--paper);
}
.want-band p {
  margin: 0;
  font-size: 18px;
  color: var(--ink);
}
@media (prefers-color-scheme: dark) {
  .list-lede,
  .apps-count {
    --lede-ink: var(--ink-soft);
  }
  .want-band {
    --want-line: #4a4b52;
  }
}
@media (max-width: 420px) {
  .app-grid {
    grid-template-columns: 1fr;
  }
}
</style>
