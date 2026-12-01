<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { RouterLink } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import BFinal from '@/components/site/b/BFinal.vue'
import AppCard from '@/components/AppCard.vue'
import { publicAppConfig } from '@/config/publicAppConfig'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { matchesSearch, useCatalog } from '@/composables/useCatalog'
import '@/assets/site-b.css'

const { apps, loading, error, load } = useCatalog()
const category = ref('All')
const search = ref('')
const categories = computed(() => [...new Set(apps.value.map((a) => a.category))].sort())
const visibleApps = computed(() =>
  apps.value.filter((a) => (category.value === 'All' || a.category === category.value) && matchesSearch(a, search.value)),
)
onMounted(() => void load())
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>
      <header class="hero slim">
        <div class="wrap">
          <p class="eyebrow">Catalog</p>
          <h1>Find an app to install. <span class="soft-part">No server needed to look.</span></h1>
          <p class="lede">Every app in the official catalog, with what it does, the permissions it asks for and its licence. Pick one, and install it on your own server when you are ready.</p>
          <div class="row">
            <a class="btn primary" :href="publicAppConfig.installUrl">Install Automaton</a>
            <RouterLink class="btn" to="/how-catalogs-work">Publish your own catalog</RouterLink>
          </div>
        </div>
      </header>
      <section class="band alt apps-band">
        <div class="wrap apps-wrap">
          <div class="apps-tools">
            <label class="apps-search">
              <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
              <span class="visually-hidden">Search apps</span>
              <input v-model="search" type="search" placeholder="Search apps, e.g. backups" autocomplete="off" />
            </label>
            <div v-if="categories.length > 1" class="apps-pills" role="group" aria-label="Category">
              <button
                v-for="cat in ['All', ...categories]"
                :key="cat"
                type="button"
                class="tab"
                :aria-pressed="cat === category"
                @click="category = cat"
              >{{ cat }}</button>
            </div>
          </div>
          <p v-if="loading" class="soft">Reading the catalog from GitHub…</p>
          <p v-else-if="error" class="soft">The catalog could not be read right now. <a :href="publicAppConfig.exampleAppsUrl" target="_blank" rel="noopener">See it on GitHub</a>.</p>
          <p v-else-if="apps.length === 0" class="soft">The catalog is empty right now.</p>
          <template v-else>
            <p v-if="visibleApps.length === 0" class="soft">No app matches that search.</p>
            <div v-else class="app-grid">
              <AppCard
                v-for="app in visibleApps"
                :key="app.id"
                kind="catalog"
                :name="app.name"
                :author-line="`by ${app.author}`"
                :summary="app.summary"
                :icon-url="app.icon"
                :cover-url="app.screenshots[0] ?? null"
                :category="app.category"
                :detail-to="`/catalog/${app.id}`"
                :licence="app.license"
              />
            </div>
          </template>
          <p class="soft apps-note">Read live from the repository's <code>catalog.json</code>.</p>
        </div>
      </section>
    </main>
    <BFinal />
    <BFooter />
  </div>
</template>

<style scoped>
.hero h1 .soft-part {
  font-family: var(--body);
  font-style: italic;
  font-weight: 400;
  color: var(--soft);
}
.apps-band {
  padding-top: 48px;
}
.apps-wrap {
  display: flex;
  flex-direction: column;
  gap: 28px;
}
.apps-tools {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: center;
}
.apps-search {
  flex: 1 1 320px;
  max-width: 460px;
  display: flex;
  align-items: center;
  gap: 10px;
  height: 48px;
  padding: 0 16px;
  border: 1px solid var(--line);
  border-radius: 12px;
  background: var(--card);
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
}
.apps-pills .tab {
  height: 44px;
  padding: 0 16px;
  font-size: 15px;
  font-weight: 500;
}
.app-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
  gap: 24px;
}
.apps-note {
  margin-top: 14px;
  font-size: 14px;
}
@media (max-width: 420px) {
  .app-grid {
    grid-template-columns: 1fr;
  }
}
</style>
