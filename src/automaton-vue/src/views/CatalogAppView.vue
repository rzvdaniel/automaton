<script setup lang="ts">
import { computed, onMounted, ref, watch, watchEffect } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import AppGallery from '@/components/AppGallery.vue'
import AppFacts from '@/components/AppFacts.vue'
import { publicAppConfig } from '@/config/publicAppConfig'
import { useSiteTheme } from '@/composables/useSiteTheme'
import { applySeo } from '@/seo/useSeo'
import { initialsOf, splitParagraphs } from '@/composables/appDisplay'
import {
  fetchCatalogDescription,
  normalizeStudioAddress,
  studioInstallUrl,
  useCatalog,
} from '@/composables/useCatalog'
import { useLiveApps } from '@/composables/useLiveApps'
import '@/assets/site-b.css'

const STUDIO_KEY = 'automaton.studioAddress'
const route = useRoute()
const { apps, loading, error, load } = useCatalog()
const live = useLiveApps()
const app = computed(() => apps.value.find((a) => a.id === String(route.params.id)))
const description = ref<string | null>(null)
const asking = ref(false)
const studio = ref('')
const invalid = ref(false)

// "Try it live" when the same app is published on this server's marketplace.
const liveSlug = computed(() => {
  const found = app.value
  if (!found) return null
  const match = live.apps.value.find(
    (l) => l.slug.toLowerCase() === found.id.toLowerCase() || l.name.toLowerCase() === found.name.toLowerCase(),
  )
  return match ? match.slug : null
})
const about = computed(() => splitParagraphs(description.value ?? app.value?.summary ?? ''))
const mark = computed(() => initialsOf(app.value?.name ?? '?'))
const permissionsText = computed(() => {
  const permissions = app.value?.permissions ?? []
  return permissions.length ? `Asks for ${permissions.join(', ')}.` : 'Asks for none.'
})
const facts = computed(() => {
  const found = app.value
  if (!found) return []
  return [
    { label: 'Made by', text: found.author },
    { label: 'Version', text: 'Not stated in the catalog' },
    { label: 'Needs', text: found.minServerVersion ? `Automaton ${found.minServerVersion}+` : 'Not stated' },
    { label: 'Catalog', text: found.repo, mono: true },
    { label: 'Licence', text: found.license || 'Not stated in the catalog' },
    { label: 'Source', href: found.sourceUrl, hrefText: 'GitHub' },
    { label: 'Docs', text: 'In Studio, after you install' },
  ]
})

// The router reuses this page when moving from /catalog/a to /catalog/b, so the
// About text is re-read whenever the id changes, not just once on mount.
async function refreshAbout() {
  const id = String(route.params.id)
  const found = apps.value.find((a) => a.id === id)
  const text = found ? await fetchCatalogDescription(found) : null
  if (String(route.params.id) === id) description.value = text
}
onMounted(async () => {
  await load()
  void live.load()
  try { studio.value = localStorage.getItem(STUDIO_KEY) ?? '' } catch { /* browser storage unavailable */ }
  await refreshAbout()
})
watch(() => route.params.id, () => void refreshAbout())
watchEffect(() => {
  if (typeof window === 'undefined' || !app.value) return
  applySeo({ title: `Self-host ${app.value.name} in 3 clicks`, description: app.value.summary, path: route.path })
})

function install() {
  const target = app.value
  const origin = normalizeStudioAddress(studio.value)
  if (!target || !origin) { invalid.value = true; return }
  invalid.value = false
  try { localStorage.setItem(STUDIO_KEY, origin) } catch { /* not remembered */ }
  window.location.assign(studioInstallUrl(origin, target))
}
function forget() {
  try { localStorage.removeItem(STUDIO_KEY) } catch { /* ignore */ }
  studio.value = ''
}
useSiteTheme()
</script>

<template>
  <div class="site b">
    <BHeader />
    <main>
      <section class="app-head">
        <div class="wrap app-head-wrap">
          <p><RouterLink class="back" to="/catalog">← Catalog</RouterLink></p>
          <p v-if="loading" class="soft">Reading the catalog from GitHub…</p>
          <p v-else-if="error" class="soft">The catalog could not be read right now. <a :href="publicAppConfig.exampleAppsUrl" target="_blank" rel="noopener">See it on GitHub</a>.</p>
          <p v-else-if="!app" class="soft">This app is not in the catalog. <RouterLink to="/catalog">Browse the catalog</RouterLink>.</p>
          <template v-else>
            <div class="app-title">
              <img v-if="app.icon" :src="app.icon" alt="" class="app-title-icon" />
              <div v-else class="app-title-icon mark" aria-hidden="true">{{ mark }}</div>
              <div class="app-title-text">
                <p class="eyebrow">{{ app.category }}</p>
                <h1>{{ app.name }}</h1>
                <p class="by">by {{ app.author }}</p>
                <p class="lede">{{ app.summary }}</p>
              </div>
              <div class="app-actions">
                <button v-if="!asking" class="cta" type="button" @click="asking = true">Install on your server</button>
                <RouterLink v-if="liveSlug" class="ghost" :to="`/live/${liveSlug}`">Try it live</RouterLink>
                <RouterLink class="quiet" to="/get-started">I don't have a server yet</RouterLink>
              </div>
            </div>
            <form v-if="asking" class="studio-form" @submit.prevent="install">
              <label for="studio-address"><b>Your Studio address</b></label>
              <div class="studio-row">
                <input
                  id="studio-address"
                  v-model="studio"
                  type="text"
                  inputmode="url"
                  placeholder="studio.example.com"
                  autocomplete="url"
                />
                <button class="cta small" type="submit">Open the install screen</button>
              </div>
              <p v-if="invalid" class="soft">Enter your Studio's web address, for example studio.example.com.</p>
              <p class="soft small">Remembered in this browser only. <button v-if="studio" class="tab" type="button" @click="forget">Forget it</button></p>
            </form>
          </template>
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
              <span class="note-label">Permissions</span>
              <p>{{ permissionsText }}</p>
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
  flex: 0 1 260px;
}
.cta {
  height: 52px;
  padding: 0 22px;
  display: flex;
  align-items: center;
  justify-content: center;
  border: 0;
  border-radius: 12px;
  background: var(--signal);
  color: var(--on-signal, #17181c);
  font: inherit;
  font-size: 17px;
  font-weight: 600;
  cursor: pointer;
  text-align: center;
}
.cta.small {
  height: 44px;
  font-size: 15px;
}
.ghost {
  height: 44px;
  display: flex;
  align-items: center;
  justify-content: center;
  border: 1.5px solid var(--ink);
  border-radius: 12px;
  color: var(--ink);
  text-decoration: none;
  font-weight: 500;
  font-size: 15px;
}
.quiet {
  text-align: center;
  font-size: 14px;
  color: var(--soft);
  text-decoration: none;
}
.quiet:hover {
  color: var(--ink);
}
.studio-form {
  display: flex;
  flex-direction: column;
  gap: 10px;
  max-width: 560px;
}
.studio-row {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
}
.studio-row input {
  flex: 1 1 280px;
  min-width: 0;
  padding: 10px 14px;
  border-radius: 10px;
  border: 1px solid var(--line);
  background: var(--card);
  color: var(--ink);
  font: inherit;
}
.studio-form .small {
  font-size: 14px;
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
  gap: 8px;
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
