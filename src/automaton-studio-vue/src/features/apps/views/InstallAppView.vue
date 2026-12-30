<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { isAxiosError } from 'axios'
import Button from 'primevue/button'
import Checkbox from 'primevue/checkbox'
import InputText from 'primevue/inputtext'
import InfoButton from '../components/InfoButton.vue'
import InfoPopover from '../components/InfoPopover.vue'
import AppFilterBar from '../components/AppFilterBar.vue'
import InstallConnections from '../components/InstallConnections.vue'
import { useToast } from 'primevue/usetoast'
import Select from 'primevue/select'
import { appsService } from '../services/apps.service'
import { actionSchedulesService } from '../services/action-schedules.service'
import { adminAppsService } from '@/features/admin/services/adminAppsService'
import { runnersService } from '@/features/runners/services/runners.service'
import { getDeploymentTargetRunnerOptions } from '../utils/deployment-target-runner'
import { renderMarkdown } from '@/shared/utils/markdown'
import { describeCron } from '../utils/app-overview'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { GIT_TOKEN_SECRET, type InstallManifest, type InstallSource } from '../types/apps.types'

const route = useRoute()
const router = useRouter()
const authStore = useAuthStore()
const toast = useToast()
const sourceId = String(route.params.sourceAppId ?? '')
// A catalog entry or a pasted Git address arrives as repo, folder and commit in the address.
const gitSource = route.query.repo
  ? { repo: String(route.query.repo), folder: String(route.query.folder ?? ''), commit: String(route.query.commit ?? ''), branch: route.query.branch ? String(route.query.branch) : undefined, tokenSecret: route.query.private ? GIT_TOKEN_SECRET : undefined }
  : null

const source = ref<InstallSource | null>(null)
const loadError = ref<string | null>(null)
const name = ref('')
const settings = reactive<Record<string, string>>({})
const secrets = reactive<Record<string, string>>({})
const schedules = reactive<Record<string, boolean>>({})
const approvePermissions = ref(true)
const runnerOptions = ref<Array<{ label: string; value: string; disabled: boolean }>>([])
const runnerId = ref<string | null>(null)
const installing = ref(false)
const error = ref<string | null>(null)
const tab = ref<'settings' | 'secrets' | 'access'>('settings')
const filterText = ref('')
const show = ref<'all' | 'required' | 'filled'>('all')
const revealed = reactive<Record<string, boolean>>({})

function setTab(next: 'settings' | 'secrets' | 'access') {
  tab.value = next
  filterText.value = ''
}

const manifest = computed<InstallManifest>(() => source.value?.application ?? {})
const isAdministrator = computed(() => authStore.user?.roles?.includes('SysAdmin') ?? false)
const readmeHtml = computed(() => (source.value?.readme?.trim() ? renderMarkdown(source.value.readme) : ''))
const permissions = computed(() => manifest.value.permissions ?? [])
const neededApps = ref<InstanceType<typeof InstallConnections> | null>(null)
const connectionsReady = computed(() => !manifest.value.connections?.length || (neededApps.value?.ready ?? false))
const missingRequired = computed(() => [
  ...(manifest.value.settings ?? []).filter((item) => item.required && !settings[item.name]?.trim()).map((item) => item.name),
  ...(manifest.value.secrets ?? []).filter((item) => !item.from && !item.optional && !secrets[item.name]).map((item) => item.name),
])

onMounted(async () => {
  try {
    source.value = gitSource ? await appsService.getGitInstallSource(gitSource) : await appsService.getInstallSource(sourceId)
    name.value = source.value.name
    for (const item of manifest.value.settings ?? []) settings[item.name] = item.default ?? ''
    for (const item of manifest.value.schedules ?? []) schedules[item.name] = true
    if (!manifest.value.settings?.length && manifest.value.secrets?.length) tab.value = 'secrets'
    else if (!manifest.value.settings?.length && !manifest.value.secrets?.length && ((manifest.value.permissions?.length ?? 0) > 0 || (manifest.value.schedules?.length ?? 0) > 0)) tab.value = 'access'
    try {
      runnerOptions.value = getDeploymentTargetRunnerOptions(await runnersService.list())
      runnerId.value = runnerOptions.value.find((option) => !option.disabled)?.value ?? null
    } catch {
      runnerOptions.value = []
    }
  } catch (failure) {
    loadError.value = message(failure, gitSource ? 'This app cannot be installed from that source.' : 'This app cannot be installed: it is not published, not forkable, or has no source.')
  }
})

function message(failure: unknown, fallback: string) {
  return isAxiosError(failure) ? failure.response?.data?.detail ?? failure.response?.data?.message ?? failure.response?.data?.error ?? fallback : fallback
}

function defaultOf(key: string) {
  return manifest.value.settings?.find((item) => item.name === key)?.default ?? ''
}

async function createSchedules(appId: string) {
  for (const item of manifest.value.schedules ?? []) {
    if (!schedules[item.name]) continue
    await actionSchedulesService.create({
      applicationId: appId,
      actionKey: item.action,
      name: `${name.value.trim()}: ${item.name}`,
      description: item.description ?? undefined,
      executionScope: 'AppRunner',
      scheduleType: item.cron ? 'Cron' : 'Interval',
      cronExpression: item.cron ?? undefined,
      intervalSeconds: item.cron ? undefined : item.intervalSeconds ?? undefined,
      timeZone: item.timeZone ?? 'Etc/UTC',
      enabled: true,
      concurrencyPolicy: 'SkipIfRunning',
      misfirePolicy: 'Skip',
      input: item.input ?? {},
    })
  }
}

const settingItems = computed(() => manifest.value.settings ?? [])
const secretItems = computed(() => manifest.value.secrets ?? [])
const settingRequired = (item: { name: string; required?: boolean }) => !!item.required
const secretRequired = (item: { from?: string | null; optional?: boolean }) => !item.from && !item.optional
const settingsFilled = computed(() => settingItems.value.filter((item) => settings[item.name]?.trim()).length)
const secretsFilled = computed(() => secretItems.value.filter((item) => secrets[item.name]).length)
const requiredTotal = computed(() => settingItems.value.filter(settingRequired).length + secretItems.value.filter(secretRequired).length)
const requiredFilled = computed(() => requiredTotal.value - missingRequired.value.length)
const hasAccess = computed(() => permissions.value.length > 0 || (manifest.value.schedules?.length ?? 0) > 0)
const accessCount = computed(() => permissions.value.length + (manifest.value.schedules?.length ?? 0))
const statusLine = computed(() => {
  const unapproved = permissions.value.length && (!isAdministrator.value || !approvePermissions.value) ? permissions.value : []
  const permSuffix = unapproved.length ? ` · Permissions need approval: ${unapproved.join(', ')}` : ''
  if (missingRequired.value.length > 0) return `Fill ${missingRequired.value.join(', ')} to install${permSuffix}`
  const parts = [`Required ${requiredFilled.value} of ${requiredTotal.value} filled`]
  if (settingItems.value.length) parts.push(`Settings ${settingsFilled.value} of ${settingItems.value.length}`)
  if (secretItems.value.length) parts.push(`Secrets ${secretsFilled.value} of ${secretItems.value.length}`)
  return parts.join(' · ') + permSuffix
})

const isGitHubRepo = (repo: string) => /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo) && !repo.includes('://')
/** The app's docs at the pinned commit: docs/README.md when the install shows one, else the folder. Git installs use their own repo and ref; non-GitHub hosts link the repository. */
const docsUrl = computed<string | null>(() => {
  const git = source.value?.git
  if (!git?.repo?.trim() || !git?.commit?.trim()) return null
  const repo = git.repo.trim()
  const commit = git.commit.trim()
  const folder = (git.folder ?? '').trim().replace(/^\/+|\/+$/g, '')
  if (!isGitHubRepo(repo)) return repo.includes('://') ? repo : `https://${repo}`
  if (source.value?.readme?.trim()) {
    const path = folder ? `${folder}/docs/README.md` : 'docs/README.md'
    return `https://github.com/${repo}/blob/${commit}/${path}`
  }
  return folder ? `https://github.com/${repo}/tree/${commit}/${folder}` : `https://github.com/${repo}/tree/${commit}`
})
const docsAboutLabel = computed(() => {
  const git = source.value?.git
  if (!git) return ''
  if (!isGitHubRepo(git.repo.trim())) return 'Repository ↗'
  return source.value?.readme?.trim() ? 'README on GitHub ↗' : 'Repository on GitHub ↗'
})

const infoPopover = ref<InstanceType<typeof InfoPopover> | null>(null)
interface Row { name: string; description?: string | null; required: boolean; note?: string }
const rows = computed<Row[]>(() => {
  if (tab.value === 'settings') return settingItems.value.map((item) => ({ name: item.name, description: item.description, required: settingRequired(item) }))
  if (tab.value === 'secrets')
    return secretItems.value.map((item) => ({
      name: item.name,
      description: item.description,
      required: secretRequired(item),
      note: item.from ? `Can come from your ${item.from.split(':')[0]} vault` : item.optional ? 'Optional' : undefined,
    }))
  return []
})
const valueOf = (row: Row) => (tab.value === 'settings' ? settings[row.name] : tab.value === 'secrets' ? secrets[row.name] : '') ?? ''
const isEmptyRequired = (row: Row) => row.required && !valueOf(row).trim()
const groupOf = (name: string) => {
  const prefix = name.split('_')[0]
  return name.includes('_') && prefix ? `${prefix}_*` : 'General'
}
const groups = computed(() => {
  const query = filterText.value.trim().toLowerCase()
  const visible = rows.value.filter(
    (row) =>
      (!query || row.name.toLowerCase().includes(query) || (row.description ?? '').toLowerCase().includes(query)) &&
      (show.value === 'all' || (show.value === 'required' ? row.required : !!valueOf(row).trim())),
  )
  // Names sharing a prefix with at least one other name form a group; the rest are General.
  const counts = new Map<string, number>()
  for (const row of rows.value) counts.set(groupOf(row.name), (counts.get(groupOf(row.name)) ?? 0) + 1)
  const result = new Map<string, Row[]>()
  for (const row of visible) {
    const key = (counts.get(groupOf(row.name)) ?? 0) > 1 ? groupOf(row.name) : 'General'
    result.set(key, [...(result.get(key) ?? []), row])
  }
  return [...result.entries()].sort(([a], [b]) => (a === 'General' ? -1 : b === 'General' ? 1 : a.localeCompare(b))).map(([title, items]) => ({ title, items }))
})
const showPills = computed(() => [
  { value: 'all', label: `All ${counts.value.all}` },
  { value: 'required', label: `Required ${counts.value.required}` },
  { value: 'filled', label: `Filled ${counts.value.filled}` },
])
const counts = computed(() => ({
  all: rows.value.length,
  required: rows.value.filter((row) => row.required).length,
  filled: rows.value.filter((row) => valueOf(row).trim()).length,
}))
function setValue(row: Row, value: string) {
  if (tab.value === 'settings') settings[row.name] = value
  else if (tab.value === 'secrets') secrets[row.name] = value
}

async function install() {
  error.value = null
  const values = [
    // A setting left at its default is not saved, so the app keeps following the default.
    ...Object.entries(settings).filter(([key, value]) => value.trim() && value !== defaultOf(key)),
    ...Object.entries(secrets).filter(([, value]) => value),
  ]
  const picks = neededApps.value?.picked() ?? []
  installing.value = true
  let appId: string | null = null
  let stage = ''
  try {
    stage = 'create'
    const app = await (gitSource ? appsService.installFromGit(gitSource, name.value.trim(), runnerId.value ?? undefined) : appsService.install(sourceId, name.value.trim(), runnerId.value ?? undefined))
    appId = app.id
    stage = 'Saving settings and secrets'
    for (const [key, value] of values) await appsService.setSecret(app.id, key, value)
    stage = 'Approving the requested permissions'
    if (isAdministrator.value && approvePermissions.value)
      for (const permission of permissions.value) await adminAppsService.setPermission(app.id, permission, true)
    stage = 'Connecting it to the other app'
    const open = (await neededApps.value?.connect(app.id, picks)) ?? []
    if (open.length > 0)
      toast.add({ severity: 'warn', summary: `Not connected yet: ${open.join(', ')}`, detail: 'It changed, or could not be reached. Look at the Connections tab.' })
    stage = 'Creating the schedules'
    await createSchedules(app.id)
    stage = 'Starting the first deploy'
    await appsService.deployStoredSource(app.id)
    await router.push({ name: 'app-editor', params: { id: app.id } })
  } catch (failure) {
    if (appId) {
      toast.add({ severity: 'warn', summary: `${name.value.trim()} was created, but the install stopped`, detail: `${stage} failed: ${message(failure, 'Failed.')} Open Overview to fix it and deploy again.` })
      await router.push({ name: 'app-editor', params: { id: appId } })
    } else {
      // Nothing was created, so keep every entry and offer to try again.
      error.value = `${name.value.trim() || 'The app'} was not installed. ${message(failure, failure instanceof Error ? failure.message : 'Try again.')}`
      installing.value = false
    }
  }
}

const scheduleSummary = (item: { cron?: string | null; timeZone?: string | null; intervalSeconds?: number | null }) =>
  item.cron ? (describeCron(item.cron, item.timeZone) ?? `on cron ${item.cron}`) : `every ${item.intervalSeconds} seconds`
</script>

<template>
  <div class="install-app" :class="{ 'install-app--scrolls': manifest.connections?.length }">
    <div v-if="loadError" class="install-note" role="alert">{{ loadError }}</div>
    <div v-else-if="!source" class="text-color-secondary">Loading…</div>

    <template v-else>
      <div class="crumb"><router-link :to="{ name: 'apps-catalog' }">Catalog</router-link> / {{ source.name }}</div>
      <header class="install-head">
        <div class="install-icon" aria-hidden="true">{{ source.name.slice(0, 1).toUpperCase() }}</div>
        <div class="install-title">
          <h1>Install {{ source.name }}</h1>
          <p v-if="source.summary">{{ source.summary }}</p>
          <p v-else-if="source.creatorDisplayName">by {{ source.creatorDisplayName }}</p>
          <a v-if="docsUrl" :href="docsUrl" target="_blank" rel="noopener" class="docs-link" data-testid="install-docs-header">Read the docs ↗</a>
        </div>
        <div class="install-actions">
          <div class="install-buttons">
            <Button label="Cancel" severity="secondary" outlined :disabled="installing" @click="router.back()" />
            <Button
              :label="installing ? 'Installing…' : 'Install ' + source.name"
              :loading="installing"
              :disabled="installing || !name.trim() || !runnerId || missingRequired.length > 0 || !connectionsReady"
              @click="install"
            />
          </div>
          <div class="install-state" data-testid="install-status" aria-live="polite"><span class="dot"></span>{{ statusLine }}</div>
        </div>
      </header>

      <div v-if="error" class="install-note" role="alert" data-testid="install-error">
        <span>{{ error }}</span>
        <Button label="Try again" size="small" severity="secondary" outlined :disabled="installing" @click="install" />
      </div>

      <div class="install-grid">
        <div class="install-col">
          <section class="card install-basics">
            <h2>Basics</h2>
            <div class="row2">
              <div class="field">
                <label for="install-name" class="lbl">Name of your install</label>
                <InputText id="install-name" v-model="name" maxlength="200" :disabled="installing" />
                <small class="help">Your copy gets this name. You can install the same app more than once.</small>
              </div>
              <div class="field">
                <label for="install-runner" class="lbl">Runner</label>
                <Select v-model="runnerId" input-id="install-runner" :options="runnerOptions" option-label="label" option-value="value" option-disabled="disabled" placeholder="Choose where the app runs" :disabled="installing" />
                <small class="help">{{ runnerOptions.length ? 'Where the app runs' : 'No Runner is available to you yet; connect one first.' }}</small>
              </div>
            </div>
          </section>

          <InstallConnections v-if="manifest.connections?.length" ref="neededApps" :connections="manifest.connections" :opens-to-internet="!!manifest.openPaths?.length" :disabled="installing" />

          <section v-if="settingItems.length || secretItems.length || hasAccess" class="card install-list-card">
            <div class="tools">
              <div class="tabs" role="tablist">
                <button type="button" role="tab" class="tab" :class="{ on: tab === 'settings' }" :aria-selected="tab === 'settings'" @click="setTab('settings')">Settings<span class="cnt">{{ settingItems.length }}</span></button>
                <button type="button" role="tab" class="tab" :class="{ on: tab === 'secrets' }" :aria-selected="tab === 'secrets'" @click="setTab('secrets')">Secrets<span class="cnt">{{ secretItems.length }}</span></button>
                <button v-if="hasAccess" type="button" role="tab" class="tab" :class="{ on: tab === 'access' }" :aria-selected="tab === 'access'" @click="setTab('access')">Access<span class="cnt">{{ accessCount }}</span></button>
              </div>
              <AppFilterBar
                v-if="tab !== 'access'"
                v-model:search="filterText"
                class="filters"
                label="Filter"
                group-label="Show"
                input-name="install-app-filter"
                input-test-id="install-filter"
                :placeholder="tab === 'settings' ? 'Filter settings' : 'Filter secrets'"
                :pills="showPills"
                :active="(value) => show === value"
                @select="show = $event as typeof show"
              />
            </div>
            <p v-if="tab === 'secrets'" class="help m-0">Stored encrypted and never shown again.</p>
            <div class="list" role="tabpanel">
              <template v-if="tab === 'access'">
                <template v-if="permissions.length">
                  <div class="grp">Permissions</div>
                  <div class="perm-list"><code v-for="permission in permissions" :key="permission">{{ permission }}</code></div>
                  <div v-if="isAdministrator" class="check">
                    <Checkbox v-model="approvePermissions" input-id="approve-permissions" binary :disabled="installing" />
                    <label for="approve-permissions">Approve these permissions for this install</label>
                  </div>
                  <p v-else class="help m-0">A system administrator must approve these before the app can use them.</p>
                </template>
                <template v-if="manifest.schedules?.length">
                  <div class="grp">Schedules</div>
                  <div v-for="item in manifest.schedules" :key="item.name" class="check">
                    <Checkbox v-model="schedules[item.name]" :input-id="`schedule-${item.name}`" binary :disabled="installing" />
                    <label :for="`schedule-${item.name}`">
                      {{ item.name }}
                      <small class="help block">Runs <code>{{ item.action }}</code> {{ scheduleSummary(item) }}<template v-if="item.description"> · {{ item.description }}</template></small>
                    </label>
                  </div>
                </template>
              </template>
              <template v-else>
                <p v-if="!groups.length" class="help block" data-testid="install-empty">
                  <template v-if="filterText.trim()">No {{ tab }} match '{{ filterText.trim() }}'. <button type="button" class="show" data-testid="clear-filter" @click="filterText = ''">Clear filter</button></template>
                  <template v-else>No {{ tab }} yet.</template>
                </p>
                <template v-for="group in groups" :key="group.title">
                  <div class="grp">{{ group.title }}</div>
                  <div v-for="row in group.items" :key="row.name" class="srow">
                    <div class="sname">
                      <label :for="`${tab}-${row.name}`" class="mono">{{ row.name }}</label>
                      <span v-if="row.required" class="pill">Required</span>
                    </div>
                    <div class="value">
                      <InputText
                        :id="`${tab}-${row.name}`"
                        :model-value="valueOf(row)"
                        :autocomplete="tab === 'secrets' ? 'off' : undefined"
                        :spellcheck="tab === 'secrets' ? false : undefined"
                        :placeholder="'Empty'"
                        :class="{ 'value-box': true, 'is-missing': isEmptyRequired(row), masked: tab === 'secrets' && !revealed[row.name] }"
                        :disabled="installing"
                        @update:model-value="(value) => setValue(row, String(value ?? ''))"
                      />
                    </div>
                    <span class="after">
                      <button v-if="tab === 'secrets'" type="button" class="show" :aria-label="`${revealed[row.name] ? 'Hide' : 'Show'} ${row.name}`" @click="revealed[row.name] = !revealed[row.name]">{{ revealed[row.name] ? 'Hide' : 'Show' }}</button>
                      <InfoButton :title="row.name" :text="row.description" :label="`About ${row.name}`" @open="infoPopover?.toggle($event)" />
                    </span>
                    <span v-if="row.note" class="help note">{{ row.note }}</span>
                  </div>
                </template>
              </template>
            </div>
          </section>
        </div>

        <aside class="install-col install-side">
          <section class="card" data-testid="public-access-notice">
            <h2>Who can open it</h2>
            <div class="install-state"><span class="dot"></span>Private after install: you and people you share with</div>
            <p v-if="manifest.publicAccess" class="help m-0">
              {{ manifest.publicAccess.level === 'required' ? 'Needs public access.' : 'Works best public:' }}
              {{ manifest.publicAccess.reason }}
              Change it on the app page after installing: choose Change next to "Who can open it", then "Anyone on the internet".
            </p>
            <p v-if="manifest.openPaths?.length" class="help m-0">
              These paths already answer without sign-in while the app is private: <code>{{ manifest.openPaths.join(', ') }}</code>.
            </p>
          </section>

          <section class="card">
            <h2>About this app</h2>
            <dl v-if="source.git" class="install-source">
              <div v-if="docsUrl" class="kv first"><dt>Docs</dt><dd><a :href="docsUrl" target="_blank" rel="noopener" data-testid="install-docs-about">{{ docsAboutLabel }}</a></dd></div>
              <div class="kv" :class="{ first: !docsUrl }"><dt>Source</dt><dd><a :href="`https://github.com/${source.git.repo}`" target="_blank" rel="noopener">{{ source.git.repo }}</a><template v-if="source.git.folder"> / {{ source.git.folder }}</template></dd></div>
              <div v-if="gitSource?.tokenSecret" class="kv"><dt>Private</dt><dd data-testid="install-private">If GitHub asks for it, read with your saved <code>{{ gitSource.tokenSecret }}</code>, which is then also saved with the app for updates</dd></div>
              <div class="kv"><dt>Pinned commit</dt><dd><a :href="`https://github.com/${source.git.repo}/tree/${source.git.commit}/${source.git.folder}`" target="_blank" rel="noopener"><code>{{ source.git.commit.slice(0, 12) }}</code></a></dd></div>
              <div class="kv"><dt>Permissions</dt><dd>{{ permissions.length ? `${permissions.length} requested` : 'None requested' }}</dd></div>
            </dl>
            <p v-else class="help m-0">Permissions: {{ permissions.length ? `${permissions.length} requested` : 'None requested' }}</p>
          </section>

          <section v-if="readmeHtml" class="card install-readme">
            <h2>README</h2>
            <article class="prose" data-testid="install-readme" v-html="readmeHtml" />
          </section>
        </aside>
      </div>
    </template>
    <InfoPopover ref="infoPopover" />
  </div>
</template>

<style scoped>
.install-app { display: flex; flex-direction: column; gap: 14px; height: calc(100dvh - 8rem); min-height: 0; color: var(--ink); }
.crumb { font-size: 13px; color: var(--ink-soft); }
.crumb a, .install-source a { color: var(--signal-ink); text-decoration: none; }
.install-head { display: flex; align-items: center; gap: 14px; }
.install-icon { width: 44px; height: 44px; border-radius: 11px; background: var(--ink); color: var(--paper); display: flex; align-items: center; justify-content: center; font-family: var(--display); font-weight: 700; font-size: 20px; flex: none; }
.install-title { flex: 1; min-width: 0; }
h1 { margin: 0; font-family: var(--display); font-size: 26px; line-height: 1.15; }
h2 { margin: 0; font-family: var(--display); font-size: 16px; }
.install-title p { margin: 2px 0 0; color: var(--ink-soft); font-size: 13px; }
.docs-link { display: inline-flex; align-items: center; gap: 6px; margin-top: 6px; font-size: 13px; font-weight: 600; color: var(--signal-ink); text-decoration: none; }
.docs-link:hover { text-decoration: underline; }
.install-actions { display: flex; flex-direction: column; align-items: flex-end; gap: 6px; flex: none; }
.install-buttons { display: flex; gap: 10px; }
.install-state { display: flex; align-items: center; gap: 8px; font-size: 12.5px; color: var(--ink-soft); }
.dot { width: 8px; height: 8px; border-radius: 50%; background: var(--ink-soft); flex: none; }
.install-note { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 8px 14px; border: 1px solid var(--signal); border-radius: 10px; background: var(--panel); color: var(--signal-ink); font-size: 13px; }
.install-grid { flex: 1; min-height: 0; display: grid; grid-template-columns: minmax(0, 1fr) 320px; gap: 16px; }
.install-col { display: flex; flex-direction: column; gap: 16px; min-height: 0; min-width: 0; }
.card { background: var(--paper); border: 1px solid var(--line); border-radius: 14px; padding: 16px 18px; display: flex; flex-direction: column; gap: 12px; box-sizing: border-box; min-width: 0; }
.install-basics { flex: none; }
.install-list-card { flex: 1; min-height: 0; padding-bottom: 0; }
.install-side { overflow-y: auto; }
.install-readme { max-height: 14rem; overflow: auto; }
.row2 { display: grid; grid-template-columns: 1fr 1fr; gap: 14px; }
.field { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.lbl { font-weight: 600; font-size: 13px; }
.help { font-size: 12px; color: var(--ink-soft); overflow-wrap: anywhere; min-width: 0; }
.mono, code { font-family: var(--mono); font-size: 12.5px; }
.pill { font-size: 11px; font-weight: 600; padding: 1px 8px; border-radius: 999px; background: var(--panel); color: var(--signal-ink); border: 1px solid var(--signal); white-space: nowrap; }
.tools { display: flex; justify-content: space-between; align-items: center; gap: 12px; flex-wrap: wrap; }
.tabs { display: flex; gap: 16px; }
.tab { padding: 0 0 6px; border: 0; border-bottom: 2px solid transparent; background: none; font-family: var(--display); font-weight: 700; font-size: 16px; color: var(--ink-soft); cursor: pointer; }
.tab.on { color: var(--ink); border-bottom-color: var(--signal); }
.cnt { font-family: var(--body); font-size: 12px; font-weight: 600; margin-left: 4px; }
.tools .filters { margin-bottom: 0; width: 100%; flex-wrap: nowrap; }
.tools .filters :deep(.apps-search) { flex: 0 1 240px; }
.list { container: install-list / inline-size; flex: 1; min-height: 0; overflow: auto; margin: 0 -18px; padding: 0 18px 4px; }
.grp { position: sticky; top: 0; z-index: 1; background: var(--paper); font-size: 12px; font-weight: 600; color: var(--ink-soft); padding: 10px 0 6px; border-bottom: 1px solid var(--line); }
.srow { display: grid; grid-template-columns: 220px minmax(220px, 420px) auto minmax(0, 1fr); gap: 14px; align-items: center; padding: 6px 0; border-bottom: 1px solid var(--row-line); }
.sname { display: flex; align-items: center; gap: 8px; min-width: 0; }
.after { display: flex; align-items: center; gap: 10px; min-width: 0; }
.value { display: flex; align-items: center; gap: 8px; min-width: 0; }
.value :deep(input) { width: 100%; min-width: 0; }
.value :deep(input.value-box) { height: 32px; padding: 0 10px; font-size: 13px; }
.value :deep(input.masked) { -webkit-text-security: disc; }
.value :deep(input.is-missing) { border-color: var(--signal); box-shadow: 0 0 0 1px var(--signal); }
.show { border: 0; background: none; color: var(--signal-ink); font-size: 12.5px; cursor: pointer; }
.check { display: flex; align-items: flex-start; gap: 8px; font-size: 13px; }
.perm-list { display: flex; flex-wrap: wrap; gap: 6px; }
.kv { display: flex; justify-content: space-between; gap: 12px; padding: 8px 0; border-top: 1px solid var(--line); font-size: 13px; }
.kv.first { border-top: 0; }
.kv dt { color: var(--ink-soft); }
.kv dd { margin: 0; overflow-wrap: anywhere; text-align: right; }
.install-source { margin: 0; }
.prose :deep(.table-scroll) { overflow-x: auto; max-width: 100%; margin: 12px 0; }
.prose :deep(table) { border-collapse: collapse; font-size: 14px; }
.prose :deep(th), .prose :deep(td) { border: 1px solid var(--line); padding: 6px 10px; vertical-align: top; }
.install-app--scrolls { height: auto; }
.install-app--scrolls .install-list-card { padding-bottom: 12px; }
.install-app--scrolls .list { overflow: visible; }

@media (max-width: 900px) {
  .install-app { height: auto; }
  .install-head { flex-wrap: wrap; }
  .install-actions { align-items: stretch; width: 100%; order: 3; }
  .install-buttons > * { flex: 1; }
  .install-grid { grid-template-columns: minmax(0, 1fr); }
  .install-list-card { padding-bottom: 12px; }
  .list { overflow: visible; }
  .row2 { grid-template-columns: 1fr; }
}
@container install-list (max-width: 620px) {
  .srow { grid-template-columns: minmax(0, 420px) auto; gap: 4px 8px; }
  .after { gap: 8px; }
  .after .show { padding: 0; }
  .sname, .note { grid-column: 1 / -1; }
}
</style>
