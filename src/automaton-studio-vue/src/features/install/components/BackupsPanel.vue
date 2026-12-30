<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import CopyCommand from '@/features/apps/components/CopyCommand.vue'
import BackupKeyPaste from './BackupKeyPaste.vue'
import RestoreCheckCard from './RestoreCheckCard.vue'
import BackupStoragePanel from './BackupStoragePanel.vue'
import BackupAlertsSetting from './BackupAlertsSetting.vue'
import { installService } from '../services/install.service'
import { appsService } from '@/features/apps/services/apps.service'
import type { AppListItem } from '@/features/apps/types/apps.types'
import type { BackupResults, BackupStorageSummary, InstallationBackupStatus, RunnerBackupResult } from '../types/install.types'

const status = ref<InstallationBackupStatus | null>(null)
const loading = ref(true)
const loadError = ref<string | null>(null)
const tab = ref<'overview' | 'history' | 'storage' | 'alerts'>('overview')
const storage = ref<BackupStorageSummary | null>(null)
const results = ref<BackupResults | null>(null)
const historyShown = ref(14)
const allMachines = ref(false)
const openMachine = ref<string | null>(null)
const openBackup = ref<string | null>(null)
const apps = ref<AppListItem[]>([])
const appsLoaded = ref(false)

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
const isOld = (iso: string) => Date.now() - new Date(iso).getTime() > staleHours * 3600_000
const stale = computed(() => {
  const last = status.value?.lastSuccessAt
  return !last || Date.now() - new Date(last).getTime() > staleHours * 3600_000
})

onMounted(() => { load(); loadApps(); loadStorage(); loadVerified() })

const verifiedAt = ref<string | null>(null)
async function loadVerified() {
  try { verifiedAt.value = (await installService.getBackupAlertAddresses()).offSiteVerifiedAt } catch { verifiedAt.value = null }
}

async function loadApps() {
  try {
    apps.value = (await appsService.getApps()).sort((a, b) => a.name.localeCompare(b.name))
  } catch {
    apps.value = [] // the apps under each machine are a hint; the rest stays usable
  } finally {
    appsLoaded.value = true
  }
}

async function loadStorage() {
  const [settings, reported] = await Promise.allSettled([installService.getBackupStorage(), installService.getBackupResults()])
  storage.value = settings.status === 'fulfilled' ? settings.value : null
  results.value = reported.status === 'fulfilled' ? reported.value : null
}

interface MachineRow { id: string; name: string; sub: string; when: string; size: string; bad: boolean; localOnly: boolean; problem: string; apps: string[] }
const appsOn = (runnerId: string) => apps.value.filter((app) => app.runner?.id === runnerId).map((app) => app.name)
const machines = computed<MachineRow[]>(() => {
  const rows = (results.value?.runners ?? []).map((run: RunnerBackupResult) => {
    const old = isOld(run.finishedAtUtc)
    const bad = run.outcome !== 'succeeded' || old
    const nothingToCopy = run.apps === 0
    const copy = run.offSite ? (nothingToCopy ? 'No app data' : 'Local + off-site') : 'On this machine only'
    return {
      id: run.runnerId, name: run.runnerName, sub: run.offSite && !nothingToCopy ? 'Local and off-site' : 'Local copy',
      when: bad && old ? `${ago(run.finishedAtUtc)}` : formatDate(run.finishedAtUtc),
      size: bad && run.outcome !== 'succeeded' ? (run.errors[0] ?? 'The backup failed') : `${formatSize(run.bytesAdded)}, took ${run.seconds} s`,
      bad, localOnly: !run.offSite, problem: bad ? 'Not backed up' : copy,
      apps: appsOn(run.runnerId),
    }
  })
  const silent = (results.value?.unreported ?? []).map((machine) => ({
    id: machine.runnerId, name: machine.runnerName, sub: 'No copy yet', when: 'Never', size: 'No backup has been reported.',
    bad: true, localOnly: true, problem: 'Not backed up',
    apps: appsOn(machine.runnerId),
  }))
  return [...rows, ...silent].sort((a, b) => Number(b.bad) - Number(a.bad))
})
const shownMachines = computed(() => (allMachines.value ? machines.value : machines.value.slice(0, 5)))
const badMachines = computed(() => machines.value.filter((row) => row.bad))
const offsiteOn = computed(() => !!storage.value?.configured)
const serverCopyFailed = computed(() => offsiteOn.value && results.value?.server?.outcome === 'failed')
const offsiteState = computed(() => {
  if (!results.value) return 'Copies could not be checked'
  const server = results.value.server
  if (!server && !machines.value.length) return 'No copy reported yet'
  const missing = machines.value.filter((row) => row.bad || row.localOnly).length
  if (missing) return `${machines.value.length - missing} of ${machines.value.length} machines up to date`
  if (!server?.offSite || isOld(server.finishedAtUtc)) return 'No current copy of the server backup'
  return machines.value.length ? 'All up to date' : 'Server backup copied; no machine has reported'
})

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
        <button
          id="backups-tab-storage" type="button" role="tab" class="tab" :class="{ on: tab === 'storage' }"
          :aria-selected="tab === 'storage'" aria-controls="backups-panel" data-test="tab-storage" @click="tab = 'storage'"
        >Storage</button>
        <button
          id="backups-tab-alerts" type="button" role="tab" class="tab" :class="{ on: tab === 'alerts' }"
          :aria-selected="tab === 'alerts'" aria-controls="backups-panel" data-test="tab-alerts" @click="tab = 'alerts'"
        >Alerts</button>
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
          <Message v-if="storage && !offsiteOn" severity="warn" :closable="false" data-test="problem-offsite">
            <b>Backups are on the same machine as the apps.</b> If a machine is lost, its backups are lost too.
            <a href="#" data-test="go-storage" @click.prevent="tab = 'storage'">Set up off-site storage</a>
          </Message>
          <Message v-if="serverCopyFailed" severity="warn" :closable="false" data-test="problem-server-copy">
            <b>The server backup was not sent off-site.</b> {{ results?.server?.message }}
          </Message>
          <Message v-for="row in badMachines" :key="row.id" severity="warn" :closable="false" data-test="problem-machine">
            <b>{{ row.name }} was not backed up.</b> {{ row.size }}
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

          <div class="grid">
            <div class="col-12 md:col-6 xl:col-3">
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
            <div class="col-12 md:col-6 xl:col-3">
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
            <div class="col-12 md:col-6 xl:col-3">
              <div class="studio-card h-full" data-test="tile-offsite">
                <div class="studio-muted">Off-site copy</div>
                <template v-if="offsiteOn">
                  <div class="text-xl font-bold">{{ storage?.bucket }}</div>
                  <div class="studio-muted">{{ offsiteState }}</div>
                  <div v-if="verifiedAt" class="studio-muted" data-test="offsite-verified">Verified {{ formatDate(verifiedAt) }}</div>
                </template>
                <template v-else>
                  <div class="text-xl font-bold">Not set up</div>
                  <a href="#" class="text-sm" @click.prevent="tab = 'storage'">Set up storage</a>
                </template>
              </div>
            </div>
            <div class="col-12 md:col-6 xl:col-3">
              <div class="studio-card h-full" data-test="tile-key">
                <div class="studio-muted">Backup key</div>
                <div class="text-xl font-bold">{{ !status.backupRecipient ? 'Not set up' : keyOnServer ? 'On this server' : 'Off this server' }}</div>
                <template v-if="status.backupRecipient && !keyOnServer">
                  <BackupKeyPaste action-label="Test my key" :run="installService.testBackupKey" />
                </template>
              </div>
            </div>
          </div>

          <section class="flex flex-column gap-2" data-test="machines">
            <h2 class="m-0 text-xl">Machines ({{ machines.length }})</h2>
            <div class="studio-card">
              <p v-if="!machines.length" class="studio-muted m-0">No machine has reported a backup yet.</p>
              <div v-for="row in shownMachines" :key="row.id" class="backup-item" data-test="machine-row">
                <button type="button" class="backup-head" :aria-expanded="openMachine === row.id" @click="openMachine = openMachine === row.id ? null : row.id">
                  <span class="machine-name"><b>{{ row.name }}</b><span class="studio-muted">{{ row.sub }}</span></span>
                  <span class="flex flex-wrap column-gap-2"><span>{{ row.when }}</span><span class="studio-muted">{{ row.size }}</span></span>
                  <span class="studio-pill" :class="{ 'studio-pill--off': row.bad || row.localOnly }">{{ row.problem }}</span>
                  <span class="studio-muted backup-hint">{{ openMachine === row.id ? 'Hide apps' : `${row.apps.length} app${row.apps.length === 1 ? '' : 's'}` }}</span>
                </button>
                <div v-if="openMachine === row.id" class="pb-3" data-test="machine-apps">
                  <div v-for="name in row.apps" :key="name">{{ name }}</div>
                  <div v-if="!row.apps.length && appsLoaded" class="studio-muted">No apps run here.</div>
                  <div class="studio-muted">To restore one app, open it and go to Backups.</div>
                </div>
              </div>
              <Button v-if="machines.length > 5" :label="allMachines ? 'Show fewer' : `Show all ${machines.length} machines`" class="mt-2" data-test="machines-all" @click="allMachines = !allMachines" />
            </div>
          </section>

          <RestoreCheckCard v-if="status.available" />

        </template>

        <BackupAlertsSetting v-else-if="tab === 'alerts'" />

        <BackupStoragePanel v-else-if="tab === 'storage'" :keep="status.keep" :nightly-time="status.nightlyTime ?? null" :schedule-available="status.available" @saved="load(false); loadStorage()" />

        <template v-else>
          <p class="studio-muted m-0" data-test="app-restore">
            The last {{ status.keep }} backups are kept; older ones are removed. Change this under Storage, Schedule.
            To restore one app, open it and go to Backups.
          </p>

          <div v-if="status.available" class="studio-card" data-test="backup-list">
            <p v-if="!status.backups.length" class="studio-muted m-0">No backups yet.</p>
            <div v-for="data in status.backups.slice(0, historyShown)" :key="data.name" class="backup-item">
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
          <Button
            v-if="status.available && status.backups.length > historyShown" label="Show more" class="align-self-start"
            data-test="history-more" @click="historyShown += 14"
          />
          <Message v-else-if="!status.available" severity="warn" :closable="false">Nightly backups are not set up on this server yet.</Message>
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
.machine-name { display: flex; flex-direction: column; min-width: 10rem; }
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
