<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import { RouterLink } from 'vue-router'
import { installService } from '@/features/install/services/install.service'
import type { InstallationBackup, InstallationBackupStatus } from '@/features/install/types/install.types'
import { appsService } from '../services/apps.service'

const props = defineProps<{ appId: string; appName: string }>()

const OFFSITE_CATALOG_ID = 'offsite-backup'
const status = ref<InstallationBackupStatus | null>(null)
const loadError = ref<string | null>(null)
const offsiteInstalled = ref<boolean | null>(null)
const openBackup = ref<string | null>(null)
const typed = ref('')
const restoring = ref(false)
const result = ref<{ ok: boolean; text: string } | null>(null)
let timer: ReturnType<typeof setTimeout> | null = null
let gone = false

const dateFormat = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false })
const formatDate = (iso: string) => dateFormat.format(new Date(iso)).replace(' at ', ', ')

function formatSize(bytes: number) {
  if (bytes < 1024 * 1024) return `${Math.max(1, Math.round(bytes / 1024))} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
}

const sizeOf = (backup: InstallationBackup) => backup.apps?.find((entry) => entry.id === props.appId)?.sizeBytes ?? 0
const holding = computed(() => (status.value?.backups ?? [])
  .filter((backup) => backup.apps?.some((entry) => entry.id === props.appId))
  .sort((a, b) => new Date(b.createdAt).getTime() - new Date(a.createdAt).getTime()))
const latest = computed(() => holding.value[0] ?? null)
const warnings = computed(() => (latest.value?.warnings ?? []).filter((warning) => warning.includes(props.appId)))
const remote = computed(() => status.value?.remoteApps?.find((entry) => entry.id === props.appId) ?? null)
const canRestore = computed(() => !!status.value?.triggerAvailable)
const confirmed = computed(() => typed.value.trim() === props.appName)

onMounted(async () => {
  try {
    status.value = await installService.getBackups()
  } catch {
    loadError.value = 'Backup status could not be loaded.'
  }
  try {
    const catalog = await appsService.getCatalog(false, { installed: true, pageSize: 100 })
    offsiteInstalled.value = catalog.apps.some((entry) => entry.id === OFFSITE_CATALOG_ID && !!entry.installedAppId)
  } catch {
    offsiteInstalled.value = null
  }
})
onBeforeUnmount(() => { gone = true; if (timer) clearTimeout(timer) })

function toggle(name: string) {
  openBackup.value = openBackup.value === name ? null : name
  typed.value = ''
  result.value = null
}

async function restore(backup: InstallationBackup) {
  if (!confirmed.value || restoring.value) return
  restoring.value = true
  result.value = null
  try {
    await installService.restoreApp(props.appId, backup.name)
    await watchRestore(backup.name)
  } catch (error) {
    const message = (error as { response?: { data?: { message?: string } } }).response?.data?.message
    result.value = { ok: false, text: message ?? 'The restore could not be started.' }
    restoring.value = false
  }
}

async function watchRestore(backupName: string) {
  for (let attempt = 0; attempt < 120 && !gone; attempt++) {
    await new Promise<void>((resolve) => { timer = setTimeout(resolve, attempt === 0 ? 2000 : 5000) })
    if (gone) return
    try { status.value = await installService.getBackups() } catch { continue }
    const run = status.value.appRestore
    if (run?.app !== props.appId || run.backup !== backupName || run.state === 'running') continue
    result.value = run.state === 'failed'
      ? { ok: false, text: run.error ?? 'The restore failed. The data was not changed.' }
      : { ok: true, text: `${props.appName} was restored from ${formatDate(holding.value.find((b) => b.name === backupName)?.createdAt ?? run.finishedAt ?? '')}.` }
    openBackup.value = null
    restoring.value = false
    return
  }
  result.value = { ok: false, text: 'The restore is still running. Check this page again in a few minutes.' }
  restoring.value = false
}
</script>

<template>
  <div class="backups-tab" data-testid="app-backups">
    <Message v-if="loadError" severity="error" :closable="false">{{ loadError }}</Message>
    <p v-else-if="!status" class="muted">Loading…</p>
    <template v-else>
      <Message v-if="remote" severity="warn" :closable="false" data-testid="remote-app">
        Not backed up: this app runs on another machine (Runner {{ remote.runner }}).
        <a href="https://automaton.monster/docs/backup-restore" target="_blank" rel="noopener">Backup docs</a>
      </Message>
      <p v-if="!holding.length && !remote" class="muted" data-testid="no-data">This app has no data to back up.</p>
      <template v-else-if="holding.length">
        <div class="tiles">
          <div class="tile" data-testid="tile-last">
            <span class="muted">Last backed up</span>
            <b>{{ formatDate(latest!.createdAt) }}</b>
            <span class="muted">{{ formatSize(sizeOf(latest!)) }} of app data</span>
          </div>
          <div class="tile" data-testid="tile-offsite">
            <span class="muted">Off-site copy</span>
            <b>{{ offsiteInstalled ? 'Set up' : offsiteInstalled === false ? 'Not set up' : 'Unknown' }}</b>
            <RouterLink v-if="offsiteInstalled === false" to="/apps/catalog" class="muted">Install Offsite Backup</RouterLink>
          </div>
          <div class="tile" data-testid="tile-next">
            <span class="muted">Next backup</span>
            <b>{{ status.nextRunAt ? formatDate(status.nextRunAt) : 'Not reported' }}</b>
            <span class="muted">With the whole server</span>
          </div>
        </div>
        <Message v-if="warnings.length" severity="warn" :closable="false" data-testid="warnings">
          <b>Some files may not be backed up.</b> <span v-for="warning in warnings" :key="warning">{{ warning }} </span>
        </Message>
        <h2 class="heading">Backups with this app's data</h2>
        <Message v-if="result" :severity="result.ok ? 'success' : 'error'" :closable="false" data-testid="restore-result">{{ result.text }}</Message>
        <ul class="list">
          <li v-for="backup in holding" :key="backup.name" class="item" :data-testid="`backup-${backup.name}`">
            <div class="head">
              <b class="when">{{ formatDate(backup.createdAt) }}</b>
              <span class="muted">{{ formatSize(sizeOf(backup)) }}</span>
              <Button
                v-if="canRestore" :label="openBackup === backup.name ? 'Cancel' : 'Restore…'" severity="secondary" size="small" class="head__action"
                :disabled="restoring" data-testid="restore-open" @click="toggle(backup.name)"
              />
            </div>
            <div v-if="openBackup === backup.name" class="detail" data-testid="restore-detail">
              <div class="danger-text">This replaces {{ appName }}'s data with the data from this backup. Anything saved since is lost. A safety backup is taken first. Other apps are not touched.</div>
              <label class="confirm">Type {{ appName }} to confirm
                <input v-model="typed" type="text" autocomplete="off" data-testid="restore-confirm-input">
              </label>
              <Button :label="`Restore ${appName}`" severity="danger" :loading="restoring" :disabled="!confirmed || restoring" data-testid="restore-confirm" @click="restore(backup)" />
            </div>
          </li>
        </ul>
        <Message v-if="!canRestore" severity="info" :closable="false">This server cannot restore an app from Studio yet. Run sudo bash /opt/automaton-server/backup.sh --install-timer once on the server to enable it.</Message>
      </template>
      <RouterLink to="/admin/backups" class="all">All server backups</RouterLink>
    </template>
  </div>
</template>

<style scoped>
.backups-tab { display: flex; flex-direction: column; gap: 1rem; }
.muted { color: var(--ink-soft); font-size: .85rem; }
.tiles { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 14px; }
.tile { display: flex; flex-direction: column; gap: 6px; padding: 16px; border: 1px solid var(--line); border-radius: 18px; background: var(--paper); min-width: 0; }
.tile b { font-size: 1.2rem; }
.heading { margin: 6px 0 0; font-size: 1.1rem; }
.list { list-style: none; margin: 0; padding: 4px 16px; border: 1px solid var(--line); border-radius: 18px; background: var(--paper); }
.item { padding: 8px 0; border-bottom: 1px solid var(--line); }
.item:last-child { border-bottom: 0; }
.head { display: flex; flex-wrap: wrap; align-items: center; gap: 8px 16px; }
.when { min-width: 11rem; }
.head__action { margin-left: auto; min-height: 44px; }
.detail { display: flex; flex-direction: column; align-items: flex-start; gap: 10px; padding: 8px 0; }
.danger-text { color: var(--signal-ink); }
.confirm { display: flex; flex-direction: column; gap: 6px; color: var(--ink-soft); width: 100%; max-width: 320px; }
.confirm input { min-height: 44px; box-sizing: border-box; padding: 0 12px; border: 1px solid var(--line); border-radius: 10px; background: var(--paper); color: var(--ink); font: inherit; }
.all { font-size: .85rem; }
@media (max-width: 720px) { .tiles { grid-template-columns: 1fr; } }
</style>
