<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import AppCard from '@/components/AppCard.vue'
import AppListToolbar from '@/components/AppListToolbar.vue'
import { publicAppConfig } from '@/config/publicAppConfig'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { matchesSearch, useCatalog } from '@/composables/useCatalog'
import { useShowMore } from '@/composables/useShowMore'
import type { CategoryCount } from '@/composables/appDisplay'
import '@/assets/site-b.css'

const { apps, loading, error, load } = useCatalog()
const category = ref('All')
const search = ref('')
const counts = computed<CategoryCount[]>(() => {
  const byName = new Map<string, number>()
  for (const app of apps.value) byName.set(app.category, (byName.get(app.category) ?? 0) + 1)
  return [...byName].map(([name, count]) => ({ name, count }))
})
const filtered = computed(() =>
  apps.value.filter((a) => (category.value === 'All' || a.category === category.value) && matchesSearch(a, search.value)),
)
const { visible, hasMore, showMore, reset } = useShowMore(filtered)
watch([search, category], reset)
onMounted(() => void load())
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>
      <header class="list-hero">
        <div class="wrap">
          <p class="list-eyebrow accent-purple">Official catalog · free to install</p>
          <h1>Apps for <span class="accent-purple">your own server</span></h1>
          <p class="list-lede">Pick one and install it in one click. No server needed to look.</p>
        </div>
      </header>
      <section class="list-body">
        <div class="wrap apps-wrap">
          <AppListToolbar v-model:search="search" v-model:category="category" :counts="counts" search-label="Search apps" />
          <p v-if="loading" class="soft">Reading the catalog from GitHub…</p>
          <p v-else-if="error" class="soft">The catalog could not be read right now. <a :href="publicAppConfig.exampleAppsUrl" target="_blank" rel="noopener">See it on GitHub</a>.</p>
          <p v-else-if="apps.length === 0" class="soft">The catalog is empty right now.</p>
          <template v-else>
            <p v-if="visible.length === 0" class="soft">No app matches that search.</p>
            <div v-else class="app-grid">
              <AppCard
                v-for="app in visible"
                :key="app.id"
                kind="catalog"
                :name="app.name"
                :author="app.author"
                :summary="app.summary"
                :icon-url="app.icon"
                :cover-url="app.screenshots[0] ?? null"
                :category="app.category"
                :detail-to="`/catalog/${app.id}`"
                :licence="app.license"
              />
            </div>
            <div v-if="hasMore" class="show-more-row">
              <button class="btn" type="button" @click="showMore">Show more</button>
            </div>
          </template>
        </div>
      </section>
    </main>
    <BFooter />
  </div>
</template>

<style scoped>
.accent-purple {
  color: var(--catalog-accent, #3f3790);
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
}
.list-hero h1 {
  margin: 0;
  font-family: var(--display);
  font-weight: 800;
  font-size: clamp(2.4rem, 6vw, 60px);
  line-height: 1.02;
  letter-spacing: -0.03em;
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
.app-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
  gap: 24px;
}
.show-more-row {
  display: flex;
  justify-content: center;
  padding-top: 8px;
}
@media (prefers-color-scheme: dark) {
  .accent-purple {
    --catalog-accent: #b3abe8;
  }
  .list-lede {
    --lede-ink: var(--ink-soft);
  }
}
@media (max-width: 420px) {
  .app-grid {
    grid-template-columns: 1fr;
  }
}
</style>
