<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { RouterLink } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import BFinal from '@/components/site/b/BFinal.vue'
import AppCard from '@/components/AppCard.vue'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { matchesLiveSearch, useLiveApps } from '@/composables/useLiveApps'
import '@/assets/site-b.css'

const { apps, loading, error, load } = useLiveApps()
const search = ref('')
const visibleApps = computed(() => apps.value.filter((a) => matchesLiveSearch(a, search.value)))
onMounted(() => void load())
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>
      <header class="hero slim">
        <div class="wrap">
          <p class="eyebrow">Live apps</p>
          <h1>Running on Automaton. <span class="soft-part">Open one, right now.</span></h1>
          <p class="lede">Apps people built with AI and published on this server. Each one has its own link, and it is running while you read this.</p>
        </div>
      </header>
      <section class="band alt apps-band">
        <div class="wrap apps-wrap">
          <label class="apps-search">
            <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="11" cy="11" r="7" /><path d="m20 20-3.5-3.5" /></svg>
            <span class="visually-hidden">Search live apps</span>
            <input v-model="search" type="search" placeholder="Search live apps" autocomplete="off" />
          </label>
          <p v-if="loading" class="soft">Reading the live apps…</p>
          <p v-else-if="error" class="soft">The live apps could not be read right now. Try again in a moment.</p>
          <p v-else-if="apps.length === 0" class="soft">No app is published yet.</p>
          <template v-else>
            <p v-if="visibleApps.length === 0" class="soft">No app matches that search.</p>
            <div v-else class="app-grid">
              <AppCard
                v-for="app in visibleApps"
                :key="app.id"
                kind="live"
                :name="app.name"
                :author-line="`by ${app.author} · ${app.category.toLowerCase()}`"
                :summary="app.summary"
                :icon-url="app.icon || null"
                :cover-url="app.screenshots[0] ?? app.icon ?? null"
                :category="app.category"
                :detail-to="`/live/${app.slug}`"
                :open-url="app.openUrl"
              />
              <RouterLink class="build-next" to="/how-setup-works">
                <span class="build-next-title">Build yours next</span>
                <span class="build-next-text">Ask your AI for an app, deploy it on your own server and publish it here.</span>
                <span class="build-next-link">How setup works →</span>
              </RouterLink>
            </div>
          </template>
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
.apps-search {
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
.app-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
  gap: 24px;
}
.build-next {
  display: flex;
  flex-direction: column;
  justify-content: center;
  gap: 10px;
  min-height: 300px;
  padding: 32px;
  border: 1.5px dashed var(--line);
  border-radius: 20px;
  color: var(--ink);
  text-decoration: none;
}
.build-next:hover {
  border-color: var(--signal);
}
.build-next-title {
  font: 700 22px var(--display);
}
.build-next-text {
  font-size: 16px;
  line-height: 1.5;
  color: var(--soft);
}
.build-next-link {
  font-weight: 600;
  color: var(--brand-ink);
}
@media (max-width: 420px) {
  .app-grid {
    grid-template-columns: 1fr;
  }
}
</style>
