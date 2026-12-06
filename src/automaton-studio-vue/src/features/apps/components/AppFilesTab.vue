<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import { appsService } from '../services/apps.service'
import type { AppFileEntry, AppFileListing } from '../types/apps.types'

const props = defineProps<{ appId: string }>()

const VIEW_LIMIT = 1024 * 1024
const listing = ref<AppFileListing | null>(null)
const path = ref('')
const total = ref<number | null>(null)
const error = ref<string | null>(null)
const viewing = ref<{ name: string; text: string } | null>(null)

const crumbs = computed(() => path.value.split('/').filter(Boolean).map((name, index, all) => ({ name, path: all.slice(0, index + 1).join('/') })))
const sorted = computed(() => [...(listing.value?.entries ?? [])].sort((a, b) =>
  Number(b.kind === 'folder') - Number(a.kind === 'folder') || a.name.localeCompare(b.name)))

const dateFormat = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric' })
const formatDate = (iso: string | null) => (iso ? dateFormat.format(new Date(iso)) : '')

function formatSize(bytes: number | null) {
  if (bytes === null) return ''
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
}

const join = (name: string) => (path.value ? `${path.value}/${name}` : name)

function describe(failure: unknown, fallback: string) {
  const status = (failure as { response?: { status?: number } })?.response?.status
  if (status === 404) return 'That folder or file is not there (any more).'
  if (status === 413) return 'This file is larger than 1 MB. Download it instead.'
  if (status === 415) return 'This file is not text. Download it instead.'
  if (status === 503) return 'The server that runs this app is not reachable right now.'
  return fallback
}

async function open(next: string) {
  error.value = null
  viewing.value = null
  try {
    const result = await appsService.listFiles(props.appId, next)
    listing.value = result
    path.value = next
    if (result.totalBytes !== null) total.value = result.totalBytes
  } catch (failure) {
    error.value = describe(failure, 'The files could not be listed.')
  }
}

async function view(entry: AppFileEntry) {
  error.value = null
  try {
    viewing.value = { name: entry.name, text: await appsService.viewFile(props.appId, join(entry.name)) }
  } catch (failure) {
    error.value = describe(failure, 'The file could not be shown.')
  }
}

async function download(entry: AppFileEntry) {
  error.value = null
  try {
    const url = URL.createObjectURL(await appsService.downloadFile(props.appId, join(entry.name)))
    const link = document.createElement('a')
    link.href = url
    link.download = entry.name
    link.click()
    URL.revokeObjectURL(url)
  } catch (failure) {
    error.value = describe(failure, 'The file could not be downloaded.')
  }
}

const canView = (entry: AppFileEntry) => entry.kind === 'file' && (entry.size ?? 0) <= VIEW_LIMIT

onMounted(() => open(''))
</script>

<template>
  <div class="files-tab" data-testid="app-files">
    <h2 class="heading">
      Files
      <span v-if="listing" class="muted" data-testid="files-total">({{ listing.volume }} volume<template v-if="total !== null"> · {{ formatSize(total) }}</template>)</span>
    </h2>
    <p v-if="error" class="error" role="alert" data-testid="files-error">{{ error }}</p>
    <nav class="crumbs" aria-label="Path" data-testid="files-breadcrumb">
      <button type="button" class="crumb" data-testid="crumb-root" @click="open('')">{{ listing?.volume ?? 'data' }}</button>
      <template v-for="crumb in crumbs" :key="crumb.path">
        <span class="muted">/</span>
        <button type="button" class="crumb" data-testid="crumb" @click="open(crumb.path)">{{ crumb.name }}</button>
      </template>
    </nav>
    <p v-if="listing && !sorted.length" class="muted" data-testid="files-empty">This folder is empty.</p>
    <ul v-if="sorted.length" class="list">
      <li v-for="entry in sorted" :key="entry.name" class="item" data-testid="file-row">
        <button v-if="entry.kind === 'folder'" type="button" class="crumb name" data-testid="open-folder" @click="open(join(entry.name))">{{ entry.name }}/</button>
        <span v-else class="name">{{ entry.name }}<span v-if="entry.kind === 'link'" class="muted"> (link)</span></span>
        <span class="muted size">{{ formatSize(entry.size) }}</span>
        <span class="muted date">{{ formatDate(entry.modified) }}</span>
        <span class="actions">
          <Button v-if="canView(entry)" label="View" size="small" severity="secondary" data-testid="view" @click="view(entry)" />
          <Button v-if="entry.kind === 'file'" label="Download" size="small" severity="secondary" data-testid="download" @click="download(entry)" />
        </span>
      </li>
    </ul>
    <section v-if="viewing" class="viewer" data-testid="file-viewer">
      <h3 class="heading">{{ viewing.name }}</h3>
      <pre class="text" data-testid="file-text">{{ viewing.text }}</pre>
    </section>
  </div>
</template>

<style scoped>
.files-tab { display: flex; flex-direction: column; gap: 14px; }
.heading { margin: 0; font-size: 1.1rem; }
.muted { color: var(--ink-soft); font-size: .85rem; font-weight: normal; }
.error { color: var(--signal-ink); margin: 0; }
.crumbs { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; }
.crumb { background: none; border: 0; padding: 4px 2px; font: inherit; color: var(--ink); cursor: pointer; text-decoration: underline; }
.list { list-style: none; margin: 0; padding: 4px 16px; border: 1px solid var(--line); border-radius: 18px; background: var(--paper); }
.item { display: grid; grid-template-columns: minmax(0, 1fr) 90px 110px auto; gap: 12px; align-items: center; padding: 8px 0; border-bottom: 1px solid var(--line); }
.item:last-child { border-bottom: 0; }
.name { overflow-wrap: anywhere; text-align: left; }
.actions { display: flex; gap: 8px; justify-content: flex-end; }
.viewer { border: 1px solid var(--line); border-radius: 18px; background: var(--paper); padding: 16px; }
.text { margin: 8px 0 0; max-height: 480px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; font-size: .85rem; }
</style>
