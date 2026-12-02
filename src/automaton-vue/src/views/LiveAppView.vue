<script setup lang="ts">
import { computed, onMounted, watchEffect } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import AppGallery from '@/components/AppGallery.vue'
import AppFacts from '@/components/AppFacts.vue'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { applySeo } from '@/seo/useSeo'
import { initialsOf, splitParagraphs } from '@/composables/appDisplay'
import { useLiveApps } from '@/composables/useLiveApps'
import '@/assets/site-b.css'

const route = useRoute()
const { apps, loading, error, load } = useLiveApps()
const app = computed(() => {
  const id = String(route.params.id).toLowerCase()
  return apps.value.find((a) => a.slug.toLowerCase() === id || a.id.toLowerCase() === id)
})
const about = computed(() => splitParagraphs(app.value?.description || app.value?.summary || ''))
const mark = computed(() => initialsOf(app.value?.name ?? '?'))
const facts = computed(() => {
  const found = app.value
  if (!found) return []
  return [
    { label: 'Made by', text: found.author },
    ...(found.published ? [{ label: 'Published', text: found.published }] : []),
    ...(found.updated ? [{ label: 'Updated', text: found.updated }] : []),
    { label: 'Category', text: found.category },
    { label: 'Help', text: 'Inside the app' },
  ]
})

onMounted(() => void load())
watchEffect(() => {
  if (typeof window === 'undefined' || !app.value) return
  applySeo({ title: `${app.value.name}, live on Automaton`, description: app.value.summary, path: route.path })
})
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>
      <section class="app-head">
        <div class="wrap app-head-wrap">
          <p><RouterLink class="back" to="/live">← Live apps</RouterLink></p>
          <p v-if="loading" class="soft">Reading the live apps…</p>
          <p v-else-if="error" class="soft">The live apps could not be read right now. Try again in a moment.</p>
          <p v-else-if="!app" class="soft">This app is not published here. <RouterLink to="/live">Browse the live apps</RouterLink>.</p>
          <div v-else class="app-title">
            <img v-if="app.icon" :src="app.icon" alt="" class="app-title-icon" />
            <div v-else class="app-title-icon mark" aria-hidden="true">{{ mark }}</div>
            <div class="app-title-text">
              <p class="eyebrow">{{ app.category }}</p>
              <h1>{{ app.name }}</h1>
              <p class="by">by {{ app.author }}</p>
              <p class="lede">{{ app.summary }}</p>
            </div>
            <div class="app-actions">
              <a
                v-if="app.openUrl"
                class="cta"
                :href="app.openUrl"
                target="_blank"
                rel="noopener"
              >Open app
                <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M7 17 17 7M9 7h8v8" /></svg>
              </a>
              <span v-if="app.host" class="host">{{ app.host }}</span>
            </div>
          </div>
        </div>
      </section>
      <AppGallery v-if="app" :screenshots="app.screenshots" :name="app.name" />
      <section v-if="app" class="app-body">
        <div class="wrap app-body-wrap">
          <article v-if="about.length" class="about">
            <h2>About</h2>
            <p v-for="(para, i) in about" :key="i">{{ para }}</p>
            <div v-if="app.tags.length" class="chips">
              <span v-for="tag in app.tags" :key="tag">{{ tag }}</span>
            </div>
          </article>
          <aside aria-label="App facts" class="facts">
            <AppFacts :facts="facts" />
            <div class="note">
              <span class="note-label">Built with Automaton</span>
              <p>Made with AI and running on its maker's own server.</p>
              <RouterLink class="note-link" to="/how-setup-works">Build your own →</RouterLink>
            </div>
          </aside>
        </div>
      </section>
    </main>
    <BFooter />
  </div>
</template>

<style scoped>
.app-head-wrap {
  display: flex;
  flex-direction: column;
  gap: 28px;
  padding-block: 40px;
}
.back {
  font-size: 15px;
  color: var(--soft);
  text-decoration: none;
}
.back:hover {
  color: var(--ink);
}
.app-title {
  display: flex;
  flex-wrap: wrap;
  gap: 28px;
  align-items: center;
}
.app-title-icon {
  width: 120px;
  height: 120px;
  flex: none;
  border-radius: 30px;
  object-fit: cover;
  box-shadow: 0 8px 24px rgba(23, 24, 28, 0.14);
}
.app-title-icon.mark {
  background: var(--brand-wash);
  color: var(--brand-ink);
  display: flex;
  align-items: center;
  justify-content: center;
  font: 500 34px var(--mono);
}
.app-title-text {
  flex: 1 1 480px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.app-title-text h1 {
  font-size: 52px;
  font-weight: 700;
  line-height: 1.04;
  letter-spacing: -0.02em;
}
.app-title-text .by {
  font-size: 16px;
  color: var(--soft);
}
.app-title-text .lede {
  max-width: 640px;
  font-size: 19px;
  line-height: 1.5;
  color: var(--soft);
}
.app-actions {
  display: flex;
  flex-direction: column;
  gap: 10px;
  flex: 0 1 240px;
}
.cta {
  height: 52px;
  padding: 0 22px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 8px;
  border-radius: 12px;
  background: var(--signal);
  color: var(--on-signal, #17181c);
  text-decoration: none;
  font-weight: 600;
  font-size: 17px;
}
.host {
  text-align: center;
  font: 400 12.5px var(--mono);
  color: var(--soft);
  overflow-wrap: anywhere;
}
.app-body-wrap {
  display: flex;
  flex-wrap: wrap;
  gap: 48px;
  align-items: flex-start;
  padding-block: 56px 96px;
}
.about {
  flex: 999 1 560px;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 16px;
  font-size: 17px;
  line-height: 1.65;
  color: var(--ink);
}
.about h2 {
  font-size: 28px;
  font-weight: 700;
}
.about .chips {
  padding-top: 6px;
}
.facts {
  flex: 1 1 300px;
  display: flex;
  flex-direction: column;
  gap: 16px;
}
.note {
  border-radius: 18px;
  background: var(--panel);
  padding: 20px 22px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.note-label {
  font: 500 12px var(--mono);
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--brand-ink);
}
.note p {
  margin: 0;
  font-size: 15.5px;
  line-height: 1.5;
}
.note-link {
  font-weight: 600;
  color: var(--brand-ink);
  text-decoration: none;
}
.note-link:hover {
  color: var(--ink);
}
@media (max-width: 640px) {
  .app-title-text h1 {
    font-size: 38px;
  }
  .app-title-icon {
    width: 88px;
    height: 88px;
    border-radius: 22px;
  }
  .app-body-wrap {
    padding-block: 40px 64px;
  }
}
</style>
