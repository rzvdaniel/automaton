<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import CopyCommand from '@/features/apps/components/CopyCommand.vue'
import { RouterLink } from 'vue-router'
import BackupKeyPaste from './BackupKeyPaste.vue'
import RestoreCheckCard from './RestoreCheckCard.vue'
import BackupAlertsSetting from './BackupAlertsSetting.vue'
import { installService } from '../services/install.service'
import { appsService } from '@/features/apps/services/apps.service'
import type { AppListItem } from '@/features/apps/types/apps.types'
import type { InstallationBackupStatus } from '../types/install.types'

const status = ref<InstallationBackupStatus | null>(null)
const loading = ref(true)
const loadError = ref<string | null>(null)
const tab = ref<'overview' | 'history'>('overview')
const openBackup = ref<string | null>(null)
const apps = ref<AppListItem[]>([])
const appsLoaded = ref(false)

// The Offsite Backup maintenance app, when it is installed on this server: matched by its catalog id, not its name.
const OFFSITE_CATALOG_ID = 'offsite-backup'
const offsiteAppId = ref<string | null>(null)
const offsiteApp = computed(() => apps.value.find((app) => app.id === offsiteAppId.value) ?? null)
const requesting = ref(false)

const uncoveredPattern = /^App (.+?) keeps files in (.+), which the backup does not cover\.$/
const remoteWarningPattern = /^App .+ runs on another machine \(Runner .+\), so the backup does not cover its data\.$/
const parsedWarnings = computed(() => (status.value?.warnings ?? []).map((line) => {
  const match = uncoveredPattern.exec(line)
  if (!match) return { line, app: '', path: '' }
  return { line, app: match[1], path: match[2] === 'its container layer' ? '' : match[2] }
}))
const uncovered = computed(() => {
  const seen = new Set<string>()
  return parsedWarnings.value.filter((item) => item.app && !seen.has(item.line) && !!seen.add(item.line))
})
const otherWarnings = computed(() => parsedWarnings.value.filter((item) => !item.app && !remoteWarningPattern.test(item.line)).map((item) => item.line))

const staleHours = 36
const stale = computed(() => {
  const last = status.value?.lastSuccessAt
  return !last || Date.now() - new Date(last).getTime() > staleHours * 3600_000
})

onMounted(() => { load(); loadApps() })

async function loadApps() {
  try {
    const [list, catalog] = await Promise.all([
      appsService.getApps(),
      appsService.getCatalog(false, { installed: true, pageSize: 100 }),
    ])
    apps.value = list.sort((a, b) => a.name.localeCompare(b.name))
    offsiteAppId.value = catalog.apps.find((entry) => entry.id === OFFSITE_CATALOG_ID)?.installedAppId ?? null
  } catch {
    apps.value = [] // the offsite tile and the restore list are hints; the history stays usable
  } finally {
    appsLoaded.value = true
  }
}

const dateFormat = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit', hour12: false })
const formatDate = (iso: string | number) => dateFormat.format(new Date(iso)).replace(' at ', ', ')

const overdue = computed(() => !!status.value?.available && !status.value.lastError && stale.value)
const failed = computed(() => !!status.value?.lastError)
const backupNowOrange = computed(() => failed.value || overdue.value)
const keyOnServer = computed(() => !!status.value?.backupRecipient && !!status.value.backupKeyCommand)

function ago(iso: string | null) {
  if (!iso) return 'Never'
  const hours = Math.floor((Date.now() - new Date(iso).getTime()) / 3600_000)
  if (hours < 1) return 'Less than an hour ago'
  return hours < 48 ? `${hours} hour${hours === 1 ? '' : 's'} ago` : `${Math.floor(hours / 24)} days ago`
}

// The host reports when its timer fires next; older servers do not, so the next run is estimated from the last one.
const nextBackup = computed(() => {
  const reported = status.value?.nextRunAt
  if (reported) return { at: formatDate(reported), estimated: false }
  const last = status.value?.lastAttemptAt ?? status.value?.lastSuccessAt
  const next = last ? new Date(last).getTime() + 24 * 3600_000 : 0
  return next > Date.now() ? { at: formatDate(next), estimated: true } : null
})

async function backUpNow() {
  requesting.value = true
  loadError.value = null
  const before = status.value?.lastAttemptAt ?? null
  try {
    await installService.startBackup()
    // The host runs the backup within moments; refresh until it reports a newer attempt.
    for (let attempt = 0; attempt < 24; attempt++) {
      await new Promise((resolve) => setTimeout(resolve, 5000))
      await load(false)
      if (status.value?.lastAttemptAt !== before) break
    }
  } catch (error) {
    const message = (error as { response?: { data?: { message?: string } } }).response?.data?.message
    loadError.value = message ?? 'The backup could not be started.'
  } finally {
    requesting.value = false
  }
}

async function load(showLoading = true) {
  loading.value = showLoading
  loadError.value = null
  try {
    status.value = await installService.getBackups()
  } catch {
    loadError.value = 'Backup status could not be loaded.'
  } finally {
    loading.value = false
  }
}

function formatSize(bytes: number) {
  if (bytes < 1024 * 1024) return `${Math.max(1, Math.round(bytes / 1024))} KB`
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
}
</script>

<template>
  <div class="flex flex-column gap-3 studio-page">
    <Message v-if="loadError" severity="error" :closable="false">{{ loadError }}</Message>
    <template v-else-if="!loading && status">
      <div class="tabs" role="tablist" aria-label="Backups sections">
        <button
          id="backups-tab-overview" type="button" role="tab" class="tab" :class="{ on: tab === 'overview' }"
          :aria-selected="tab === 'overview'" aria-controls="backups-panel" data-test="tab-overview" @click="tab = 'overview'"
        >Overview</button>
        <button
          id="backups-tab-history" type="button" role="tab" class="tab" :class="{ on: tab === 'history' }"
          :aria-selected="tab === 'history'" aria-controls="backups-panel" data-test="tab-history" @click="tab = 'history'"
        >History ({{ status.backups.length }})</button>
      </div>

      <div id="backups-panel" role="tabpanel" class="flex flex-column gap-3" :aria-labelledby="`backups-tab-${tab}`">
        <template v-if="tab === 'overview'">
          <Message v-if="!status.available" severity="warn" :closable="false">
            Nightly backups are not set up on this server yet. Update the server to turn them on
            (<code>sudo bash /opt/automaton-server/update.sh</code>).
          </Message>
          <Message v-else-if="status.lastError" severity="error" :closable="false" data-test="problem-failed">{{ status.lastError }}</Message>
          <Message v-else-if="stale" severity="warn" :closable="false" data-test="problem-overdue">
            The last successful backup is older than {{ staleHours }} hours. Check the server's automaton-backup timer.
          </Message>
          <Message v-if="status.hint" severity="warn" :closable="false">{{ status.hint }}</Message>
          <Message v-if="appsLoaded && !offsiteApp" severity="warn" :closable="false" data-test="problem-offsite">
            No off-site copy is set up. These backups live on this server: copy them, the private key and /etc/automaton to separate storage, and turn on your host's snapshots.
          </Message>
          <Message v-if="uncovered.length" severity="warn" :closable="false" data-test="problem-uncovered">
            <div class="font-semibold">The backup does not cover some app files</div>
            <div v-for="item in uncovered" :key="item.line" class="studio-muted">{{ item.app }}: <code v-if="item.path">{{ item.path }}</code><template v-else>files inside its container</template></div>
          </Message>
          <Message v-if="status.remoteApps?.length" severity="warn" :closable="false" data-test="problem-remote">
            <div class="font-semibold">Not backed up: runs on another machine</div>
            <div v-for="app in status.remoteApps" :key="app.id" class="studio-muted" data-test="remote-app">{{ app.name }} (Runner {{ app.runner }})</div>
            <a href="https://automaton.monster/docs/backup-restore" target="_blank" rel="noopener">How to protect these apps</a>
          </Message>
          <Message v-for="warning in otherWarnings" :key="warning" severity="warn" :closable="false" data-test="problem-warning">{{ warning }}</Message>

          <div class="grid">
            <div class="col-12 md:col-4">
              <div class="studio-card h-full" data-test="tile-last">
                <div class="studio-muted">Last backup</div>
                <div class="text-xl font-bold">{{ ago(status.lastSuccessAt) }}</div>
                <div class="studio-muted">{{ status.lastSuccessAt ? formatDate(status.lastSuccessAt) : 'No backup yet' }}</div>
                <template v-if="status.available">
                  <Button
                    v-if="status.triggerAvailable" label="Back up now" class="btn-main align-self-start"
                    :class="{ 'btn-alert': backupNowOrange }"
                    :loading="requesting" :disabled="requesting || (status.requestPending && !status.hint)" data-test="back-up-now" @click="backUpNow"
                  />
                  <span v-if="requesting || (status.requestPending && !status.hint)" class="studio-muted" data-test="backup-requested">
                    Backup requested. It starts within moments.
                  </span>
                  <template v-if="!status.triggerAvailable">
                    <span class="studio-muted">Back up now, run on the server:</span>
                    <CopyCommand :command="status.backupNowCommand" />
                  </template>
                </template>
              </div>
            </div>
            <div class="col-12 md:col-4">
              <div class="studio-card h-full" data-test="tile-next">
                <div class="studio-muted">Next backup</div>
                <div class="text-xl font-bold">{{ status.available ? (nextBackup && !nextBackup.estimated ? nextBackup.at : 'Tonight') : 'Not scheduled' }}</div>
                <div class="studio-muted">
                  <template v-if="status.available && nextBackup?.estimated">About {{ nextBackup.at }}, then every night</template>
                  <template v-else-if="status.available && nextBackup">Then every night</template>
                  <template v-else-if="status.available">Every night</template>
                  <template v-else>Nightly backups are off</template>
                </div>
              </div>
            </div>
            <div class="col-12 md:col-4">
              <div class="studio-card h-full" data-test="tile-offsite">
                <div class="studio-muted">Off-site copy</div>
                <template v-if="offsiteApp">
                  <div class="text-xl font-bold">{{ offsiteApp.name }}</div>
                  <RouterLink :to="`/apps/${offsiteApp.id}`" class="text-sm">Open the app to see its runs</RouterLink>
                </template>
                <template v-else-if="appsLoaded">
                  <div class="text-xl font-bold">Not set up</div>
                  <RouterLink to="/apps/catalog" class="text-sm">Install the Offsite Backup app from the Catalog</RouterLink>
                </template>
                <div v-else class="studio-muted">Checking...</div>
              </div>
            </div>
          </div>

          <RestoreCheckCard v-if="status.available" />
          <BackupAlertsSetting v-if="status.available" />

          <section v-if="keyOnServer" class="studio-card key-card" data-test="backup-key-on-server">
            <h2 class="key-card__title">Your backup key is still on this server</h2>
            <span>Anyone who breaks in could open your backups. Save the key in a password manager, then remove it. This page updates at the next backup.</span>
            <span class="studio-muted">1. Read it, and save it or compare it with your saved copy</span>
            <CopyCommand :command="status.backupKeyCommand!" data-test="backup-key-read-command" />
            <template v-if="status.backupKeyRemoveCommand">
              <span class="studio-muted">2. Remove it, only after your copy matches. Without a copy, your backups cannot be opened.</span>
              <CopyCommand :command="status.backupKeyRemoveCommand" data-test="backup-key-remove-command" />
            </template>
            <span class="studio-muted">Public key, to check which private key you need</span>
            <CopyCommand :command="status.backupRecipient!" />
            <BackupKeyPaste action-label="Test my key" :run="installService.testBackupKey" />
          </section>
          <section v-else-if="status.backupRecipient" class="studio-card" data-test="backup-key-off-server">
            <span>The key is kept off this server</span>
            <code class="key-public">{{ status.backupRecipient }}</code>
            <BackupKeyPaste action-label="Test my key" :run="installService.testBackupKey" />
          </section>
        </template>

        <template v-else>
          <p class="studio-muted m-0" data-test="app-restore">To restore one app, open it and go to Backups.</p>

          <div v-if="status.available" class="studio-card" data-test="backup-list">
            <p v-if="!status.backups.length" class="studio-muted m-0">No backups yet.</p>
            <div v-for="data in status.backups" :key="data.name" class="backup-item">
              <button
                type="button" class="backup-head" :aria-expanded="openBackup === data.name" data-test="backup-row"
                @click="openBackup = openBackup === data.name ? null : data.name"
              >
                <b class="backup-when">{{ formatDate(data.createdAt) }}</b>
                <span class="studio-muted">{{ formatSize(data.sizeBytes) }}</span>
                <span v-if="data.archiveSizeBytes === null" class="studio-pill studio-pill--off">No archive</span>
                <span class="studio-muted backup-hint">{{ openBackup === data.name ? 'Close' : 'Restore…' }}</span>
              </button>
              <div v-if="openBackup === data.name" class="flex flex-column gap-2 pb-3" data-test="restore-detail">
                <div class="restore-warning">Restoring the whole server replaces the database and keys. Everything written after this backup is lost.</div>
                <CopyCommand :command="data.restoreCommand" />
              </div>
            </div>
          </div>
          <Message v-else severity="warn" :closable="false">Nightly backups are not set up on this server yet.</Message>
        </template>
      </div>
    </template>
  </div>
</template>

<style scoped>
.tabs { display: flex; gap: 4px; border-bottom: 1px solid var(--line); overflow-x: auto; }
.tab {
  flex: none;
  min-height: 44px;
  padding: 0 14px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--ink-soft);
  font: inherit;
  white-space: nowrap;
  cursor: pointer;
}
.tab.on { border-bottom-color: var(--signal); color: var(--ink); font-weight: 600; }
.key-card { border-color: var(--signal); }
.key-card__title { margin: 0; font-size: 1.1rem; }
.key-public { overflow-wrap: anywhere; }
.backup-item { border-bottom: 1px solid var(--line); }
.backup-item:last-child { border-bottom: 0; }
.backup-head { width: 100%; min-height: 52px; display: flex; flex-wrap: wrap; gap: 6px 16px; align-items: center; background: none; border: 0; padding: 0; font: inherit; color: var(--ink); text-align: left; cursor: pointer; }
.backup-when { min-width: 11rem; }
.backup-hint { margin-left: auto; }
.restore-warning { color: var(--signal-ink); }
.btn-alert { background: var(--signal); border-color: var(--signal); color: var(--on-signal); }
.btn-alert:hover { background: var(--signal); }
</style>
