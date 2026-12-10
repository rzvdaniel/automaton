<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter, type LocationQueryRaw } from 'vue-router'
import Button from 'primevue/button'
import Dialog from 'primevue/dialog'
import Menu from 'primevue/menu'
import Textarea from 'primevue/textarea'
import ProgressSpinner from 'primevue/progressspinner'
import { useToast } from 'primevue/usetoast'
import AppActions from '../components/AppActions.vue'
import AppActivity from '../components/AppActivity.vue'
import AppSourceTab from '../components/AppSourceTab.vue'
import AppDocsTab from '../components/AppDocsTab.vue'
import AppAdminTab from '@/features/admin/components/AppAdminTab.vue'
import AppDomainTab from '../components/AppDomainTab.vue'
import AppSecrets from '../components/AppSecrets.vue'
import AppStoreListing from '../components/AppStoreListing.vue'
import AppMark from '../components/AppMark.vue'
import PinToHomeButton from '@/features/home/components/PinToHomeButton.vue'
import { useHomeStore } from '@/features/home/stores/home.store'
import AppOverview from '../components/AppOverview.vue'
import AppSettingsPage from '../components/AppSettingsPage.vue'
import AppBackupsTab from '../components/AppBackupsTab.vue'
import AppFilesTab from '../components/AppFilesTab.vue'
import ShareDialog from '../components/ShareDialog.vue'
import {
  appTabs,
  resolveAppViewFromQuery,
  withoutAuthoringQuery,
  type AppViewKey,
} from '../app-navigation'
import { actionSchedulesService, type ActionModule, type ActionSchedule } from '../services/action-schedules.service'
import { appsService, type AppActionExecution } from '../services/apps.service'
import { backendRuntimeLogClient } from '../services/backend-runtime-log-client'
import { useAppEditorStore } from '../stores/app-editor.store'
import type { AppDeploymentTarget, AppSharing } from '../types/apps.types'
import { getLiveTarget } from '../utils/deployment-target-actions'
import { getDeployedAppUrl, getPublishedAppUrl, getStudioApplicationUrl, withFirstPage } from '../utils/public-app-url'
import { accessLabel, appKindOf, getAppHealth, isActiveRun } from '../utils/app-overview'
import { useDeleteApp } from '../utils/use-delete-app'
import { restartApp } from '../utils/restart-app'
import { APP_START_PROGRESS, appActionErrorMessage } from '../utils/app-action-error'
import { approvalWaitCount, noWaits, type ApprovalWaits } from '../utils/approval-waits'
import { adminAppsService, type AdminAppPermissionStatus } from '@/features/admin/services/adminAppsService'
import { notifyWaitingChanged } from '@/features/admin/composables/waitingApprovals'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { tokenStorage } from '@/shared/services/api/axios-instance'

const route = useRoute()
const router = useRouter()
const toast = useToast()
const editorStore = useAppEditorStore()

const appId = computed(() => String(route.params.id ?? ''))
// Admin → Apps links here with ?view=admin (an approval link may say ?tab=admin).
const activeView = ref<AppViewKey>(route.query.tab === 'admin' ? 'admin' : resolveAppViewFromQuery(route.query))
// Following a link to another tab of this app (the breadcrumb's app name) changes only the query.
watch(() => route.query.view, () => {
  const view = resolveAppViewFromQuery(route.query)
  if (view !== activeView.value) activeView.value = view
})
const roles = useAuthStore().user?.roles ?? []
const isAdministrator = roles.includes('SysAdmin') || roles.includes('Admin')
// Only system administrators approve permissions (the endpoint is SysAdmin-only).
const canApprove = roles.includes('SysAdmin')
const waitingPermissions = ref<string[]>([])
const approvingPermission = ref(false)
// What waits for an administrator, for the Overview notice and the status pill; owners read it without being administrators.
const approvalWaits = ref<ApprovalWaits>(noWaits)
async function loadApprovalWaits() {
  const id = appId.value
  if (!id || app.value?.canUpdate === false) { approvalWaits.value = noWaits; return }
  try {
    const result = await appsService.getPermissions(id)
    if (id === appId.value) approvalWaits.value = { permissions: result.waiting, suspendedMachines: result.suspendedHostAccess ?? [] }
  } catch {
    approvalWaits.value = noWaits
  }
}
const needsApproval = computed(() => approvalWaitCount(approvalWaits.value) > 0)
async function loadWaitingPermissions() {
  if (!canApprove || !appId.value) return
  try {
    const items: AdminAppPermissionStatus[] = await adminAppsService.getPermissions(appId.value)
    waitingPermissions.value = items.filter((item) => item.status === 'Pending').map((item) => item.permission)
  } catch {
    waitingPermissions.value = []
  }
}
async function decidePermission(permission: string, approved: boolean) {
  approvingPermission.value = true
  try {
    await adminAppsService.setPermission(appId.value, permission, approved)
    toast.add({ severity: 'success', summary: approved ? 'Permission approved' : 'Permission rejected', life: 2500 })
  } catch {
    toast.add({ severity: 'error', summary: 'Permission update failed', life: 3000 })
  } finally {
    approvingPermission.value = false
    await permissionsChanged()
  }
}
async function permissionsChanged() {
  await Promise.all([loadWaitingPermissions(), loadApprovalWaits()])
  notifyWaitingChanged()
}
const deploymentTargets = ref<AppDeploymentTarget[]>([])
const executions = ref<AppActionExecution[]>([])
const schedules = ref<ActionSchedule[]>([])
const actions = ref<ActionModule[]>([])
const sharing = ref<AppSharing | null>(null)
const showShareDialog = ref(false)
const actionMenu = ref<InstanceType<typeof Menu> | null>(null)
const moreMenu = ref<InstanceType<typeof Menu> | null>(null)
const savedSecretCount = ref(0)
const starting = ref(false)
const activityRefresh = ref(0)
let poll: ReturnType<typeof setInterval> | null = null
let unsubscribeBackendRuntimeLogs: (() => void) | null = null

const app = computed(() => editorStore.currentApp)
const canManage = computed(() => app.value?.canUpdate !== false)
// Managers always get the tab; an administrator who does not manage the app gets it only while a data grant is active.
const grantedFiles = ref(false)
const canViewData = computed(() => canManage.value || grantedFiles.value)
watch(() => [app.value?.id, canManage.value] as const, async ([id, manages]) => {
  grantedFiles.value = false
  if (!id || manages || !isAdministrator) return
  grantedFiles.value = await appsService.filesAvailable(id)
})
const hasSecrets = computed(() => (app.value?.application?.secrets?.length ?? 0) > 0 || savedSecretCount.value > 0)
const tabs = computed(() => appTabs({
  hasActions: actions.value.length > 0,
  hasSecrets: hasSecrets.value,
  canManage: canManage.value,
  isPublishable: kind.value !== 'tool',
  isAdmin: isAdministrator,
  canRestore: canApprove,
  canViewData: canViewData.value,
  canOpenFiles: canApprove,
  waitingPermissions: waitingPermissions.value.length,
}))
/** The tab shown: a link to a tab this app or person does not have shows Overview. */
const shownView = computed<AppViewKey>(() => tabs.value.some((tab) => tab.key === activeView.value) ? activeView.value : 'overview')
const { deleting, askDelete } = useDeleteApp(() => app.value!)
/** Pause stops the app, so it asks first and says what is kept; an administrator pausing someone else's app may leave a reason. */
const pauseDialog = ref(false)
const pauseReason = ref('')
const pauseBusy = ref(false)
const pauseExplanation = computed(() => app.value?.actionsOnly
  ? 'Pause turns its schedules off; its data, secrets, settings and address are kept.'
  : 'Pause stops the app and its schedules; its data, secrets, settings and address are kept.')
/** What the app is doing right now after a menu click, shown by its name at once. */
const workLabel = ref('')
const liveDeploying = computed(() => liveTarget.value?.status === 'Deploying')
const transition = computed(() => deleting.value ? 'deleting…' : workLabel.value || (liveDeploying.value ? 'deploying…' : ''))
async function restartNow(id: string) {
  workLabel.value = 'restarting…'
  try {
    await restartApp(id, toast)
    await editorStore.refreshApp(appId.value)
  } finally {
    workLabel.value = ''
  }
}
/** An update or deploy from Overview: the pill says so until the app answers healthy again (or about five minutes pass). */
function workStarted(label: string) { workLabel.value = label }
async function workEnded(succeeded: boolean) {
  if (!succeeded) { workLabel.value = ''; return }
  try {
    for (let attempt = 0; attempt < 150; attempt++) {
      await Promise.all([editorStore.refreshApp(appId.value), refreshTargets(), refreshExecutions()])
      if (health.value === 'healthy') {
        toast.add({ severity: 'success', summary: 'Updated', detail: 'The app is healthy.', life: 4000 })
        break
      }
      await new Promise((resolve) => setTimeout(resolve, 2000))
    }
  } finally {
    workLabel.value = ''
  }
}
async function setPaused(pause: boolean) {
  if (!app.value) return
  pauseBusy.value = true
  workLabel.value = pause ? 'pausing…' : 'resuming…'
  if (!pause) toast.add({ severity: 'info', summary: 'Resuming', detail: APP_START_PROGRESS, life: 6000 })
  try {
    const state = await appsService.setPaused(app.value.id, pause, pause ? pauseReason.value.trim() || undefined : undefined)
    toast.add({ severity: state.warnings.length > 0 ? 'warn' : 'success', summary: pause ? 'Paused' : 'Resumed', detail: state.warnings[0] ?? (pause ? 'The app is paused.' : 'The app is running again.'), life: 4000 })
    pauseDialog.value = false
    pauseReason.value = ''
    await editorStore.refreshApp(appId.value)
  } catch (err: unknown) {
    toast.add({ severity: 'error', summary: 'Error', detail: appActionErrorMessage(err, err instanceof Error ? err.message : 'Could not change the app'), life: 12000 })
  } finally {
    pauseBusy.value = false
    workLabel.value = ''
  }
}
/** Owners and administrators can pause; only people who can change the app can restart or delete it. */
const moreItems = computed(() => {
  const item = app.value
  if (!item) return []
  const label = (text: string, hint: string) => ({ text, hint })
  const entries = []
  if (canManage.value && !item.isPaused && !item.actionsOnly) {
    entries.push({ ...label('Restart', 'Loads changed settings and secrets'), icon: 'pi pi-refresh', command: () => void restartNow(item.id) })
  }
  if (canManage.value || isAdministrator) {
    entries.push(item.isPaused
      ? { ...label('Resume', 'Starts the app and its schedules again'), icon: 'pi pi-play', command: () => void setPaused(false) }
      : { ...label('Pause…', pauseExplanation.value), icon: 'pi pi-pause', command: () => { pauseDialog.value = true } })
  }
  if (canManage.value) entries.push({ separator: true }, { text: 'Delete app…', icon: 'pi pi-trash', class: 'menu-danger', command: askDelete })
  return entries
})
const isPublicApp = computed(() => sharing.value?.audience === 'internet')
const publicHost = computed(() => (app.value?.publicUrl ? new URL(getPublishedAppUrl(app.value.publicUrl)).host : ''))
const kind = computed(() => (app.value ? appKindOf(app.value) : 'web'))
const liveTarget = computed(() => getLiveTarget(deploymentTargets.value))
let deployPoll: ReturnType<typeof setInterval> | null = null
watch(liveDeploying, (active) => {
  if (active && !deployPoll) {
    deployPoll = setInterval(() => void Promise.all([editorStore.refreshApp(appId.value), refreshTargets()]).catch(() => undefined), 3000)
  }
  if (!active && deployPoll) {
    clearInterval(deployPoll)
    deployPoll = null
  }
})
const lastRun = computed(() => [...executions.value].sort((a, b) => b.createdAtUtc.localeCompare(a.createdAtUtc))[0] ?? null)
// Approving in the Admin tab changes what waits, so Overview and the pill read it again when it is shown.
watch(shownView, (view) => { if (view === 'overview') void loadApprovalWaits() })
const health = computed(() => getAppHealth(editorStore.applicationState, lastRun.value))

/** The public address, once the app is published. */
// Mirrors the server's "open to the internet": published, no sign-in and a public runtime
// (the single-app API does not return canLaunchPublicly, which is why it is not used here).
const isOpenToInternet = computed(() =>
  !!app.value?.isPublished && !app.value.requiresAuthentication && app.value.runtimeVisibility !== 'private')
const publicAppUrl = computed(() => kind.value !== 'tool' && liveTarget.value?.genericRuntimeDeployed && isOpenToInternet.value && app.value?.publicUrl ? getPublishedAppUrl(app.value.publicUrl) : '')
/** The sign-in address: opens for the owner and the people it is shared with. */
const privateAppUrl = computed(() =>
  app.value && kind.value !== 'tool' && liveTarget.value?.genericRuntimeDeployed ? getDeployedAppUrl(app.value.id) : '')
/** The address of the app itself (an API's base URL); empty until it is live. */
const address = computed(() => (kind.value === 'tool' ? '' : publicAppUrl.value || privateAppUrl.value))
const openAppUrl = computed(() => withFirstPage(publicAppUrl.value, app.value) || (privateAppUrl.value && app.value?.canOpen !== false ? getStudioApplicationUrl(app.value!.id) : ''))
const access = computed(() => kind.value === 'tool' || !sharing.value ? '' : accessLabel(sharing.value.audience))
const apiReferenceUrl = computed(() => {
  const path = app.value?.application?.openApi
  return address.value && path ? new URL(path, address.value).toString() : ''
})
const runMenu = computed(() => actions.value.map((action) => ({
  label: action.name || action.key,
  command: () => void runNow(action.key),
})))
const liveOutputAvailable = computed(() => kind.value !== 'tool' && editorStore.applicationState.status === 'running')
const runtimeLogs = computed(() => editorStore.consoleEntries.filter((entry) =>
  entry.type === 'runtime-log' && entry.deploymentTargetId === liveTarget.value?.id))

function openApp() {
  if (openAppUrl.value) window.open(openAppUrl.value, '_blank', 'noopener')
}

async function copyAddress() {
  try {
    await navigator.clipboard.writeText(address.value)
    toast.add({ severity: 'success', summary: 'Address copied', life: 2000 })
  } catch {
    toast.add({ severity: 'warn', summary: 'Copy this address', detail: address.value, life: 6000 })
  }
}

// Another app's page reuses this view, so reload the waiting requests whenever the app changes.
watch(appId, () => { waitingPermissions.value = []; approvalWaits.value = noWaits; void loadWaitingPermissions(); void loadApprovalWaits() }, { immediate: true })

const homeStore = useHomeStore()
onMounted(async () => {
  void homeStore.ensureLoaded()
  // ?share=1 (and the old ?view=publishing) open the Share dialog.
  const wantsShare = route.query.share === '1' || route.query.view === 'publishing'
  await router.replace({ query: withoutAuthoringQuery(route.query) })

  unsubscribeBackendRuntimeLogs = backendRuntimeLogClient.onLog((event) => {
    if (event.appId !== appId.value) return
    if (liveTarget.value && event.deploymentTargetId !== liveTarget.value.id) return
    editorStore.addBackendRuntimeLogEntry(event)
  })

  window.addEventListener('message', handleApplicationMessage)

  try {
    await editorStore.loadApp(appId.value)
    // An administrator opening someone else's app may not list its targets; the page still opens.
    await handleTargetsChanged(await appsService.listDeploymentTargets(appId.value).catch((error: unknown) => {
      if (isAdministrator) return []
      throw error
    }))
    void loadWhatItDoes()
    void loadSharing()
    void loadSecretCount()
    if (wantsShare) showShareDialog.value = true
  } catch (error: unknown) {
    toast.add({
      severity: 'error',
      summary: 'Error',
      detail: error instanceof Error ? error.message : 'Failed to load app',
      life: 5000,
    })
    await router.push('/apps')
  }

  document.querySelector('.app-main')?.classList.add('app-main--fullscreen')
})

onUnmounted(() => {
  window.removeEventListener('message', handleApplicationMessage)
  document.querySelector('.app-main')?.classList.remove('app-main--fullscreen')
  if (poll) clearInterval(poll)
  if (deployPoll) clearInterval(deployPoll)
  void backendRuntimeLogClient.unsubscribe(appId.value)
  unsubscribeBackendRuntimeLogs?.()
  editorStore.reset()
})

watch(executions, (runs) => {
  const active = runs.some((run) => isActiveRun(run.status))
  if (active && !poll) poll = setInterval(() => void refreshExecutions(), 3000)
  if (!active && poll) {
    clearInterval(poll)
    poll = null
  }
})

async function refreshExecutions() {
  try {
    executions.value = await appsService.listActionExecutions(appId.value)
    if (activeView.value === 'activity') activityRefresh.value++
  } catch {
    // Keep the list we have; the next poll tries again.
  }
}

/** Actions, their schedules and runs: what Overview and the header button need. */
async function loadWhatItDoes() {
  if (!app.value) return
  const id = app.value.id
  const [runs, list, allSchedules] = await Promise.allSettled([
    appsService.listActionExecutions(id),
    kind.value === 'site' ? Promise.resolve([] as ActionModule[]) : actionSchedulesService.listActions(id),
    actionSchedulesService.listSchedules(),
  ])
  if (app.value?.id !== id) return
  executions.value = runs.status === 'fulfilled' ? runs.value : []
  actions.value = list.status === 'fulfilled' ? list.value : []
  schedules.value = allSchedules.status === 'fulfilled' ? allSchedules.value.filter((item) => item.applicationId === id) : []
}

async function runNow(actionKey?: string) {
  const key = actionKey ?? actions.value[0]?.key
  if (!key) return
  starting.value = true
  try {
    await appsService.runAction(appId.value, key, {})
    toast.add({ severity: 'success', summary: `Started ${key}`, life: 2500 })
    await refreshExecutions()
    handleNavigation('activity')
  } catch (error) {
    toast.add({ severity: 'error', summary: 'It could not be started', detail: error instanceof Error ? error.message : undefined, life: 5000 })
  } finally {
    starting.value = false
  }
}

function toggleRunMenu(event: Event) {
  if (actions.value.length > 1) actionMenu.value?.toggle(event)
  else void runNow()
}

function handleApplicationMessage(event: MessageEvent) {
  if (event.data?.type === 'requestToken') void handleTokenRequest(event)
}

async function handleTokenRequest(event: MessageEvent) {
  const { requestId } = event.data
  let token = tokenStorage.getAccessToken() ?? ''

  if (isTokenExpired(token)) {
    try {
      const response = await fetch(`${import.meta.env.VITE_API_BASE_URL}/api/Token/RefreshAccessToken`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({}),
      })
      if (response.ok) {
        const data = await response.json()
        tokenStorage.setAccessToken(data.accessToken)
        token = data.accessToken
      }
    } catch {
      // Keep using the current token if refresh fails.
    }
  }

  ;(event.source as WindowProxy)?.postMessage({ type: 'tokenResponse', requestId, token }, '*')
}

function isTokenExpired(token: string): boolean {
  if (!token) return true
  try {
    const encodedPayload = token.split('.')[1]
    if (!encodedPayload) return true
    const payload = JSON.parse(atob(encodedPayload)) as { exp?: number }
    return typeof payload.exp !== 'number' || payload.exp * 1000 < Date.now() + 30_000
  } catch {
    return true
  }
}

function handleNavigation(view: AppViewKey) {
  activeView.value = view
  const query: LocationQueryRaw = { ...route.query }
  delete query.settings
  if (view === 'overview') delete query.view
  else query.view = view
  void router.replace({ query })
}

async function refreshTargets() {
  await handleTargetsChanged(await appsService.listDeploymentTargets(appId.value))
}

async function handleTargetsChanged(targets: AppDeploymentTarget[]) {
  deploymentTargets.value = targets
  const live = getLiveTarget(targets)
  editorStore.setDefaultTarget(live)
  if (!live?.runner) {
    await backendRuntimeLogClient.unsubscribe(appId.value).catch(() => undefined)
    return
  }
  try {
    await backendRuntimeLogClient.subscribe(live.appId, live.id)
  } catch {
    // Live output is optional; the rest of the page works without it.
  }
}

async function loadSecretCount() {
  try {
    const settingNames = (app.value?.application?.settings ?? []).map((item) => item.name)
    savedSecretCount.value = (await appsService.listSecrets(appId.value)).filter((secret) => !settingNames.includes(secret.name)).length
  } catch {
    savedSecretCount.value = 0
  }
}

/** The Share dialog links to the Domain and Store listing tabs. */
function openFromShare(tab: 'domain' | 'store') {
  showShareDialog.value = false
  handleNavigation(tab)
}

async function loadSharing() {
  try {
    sharing.value = await appsService.getSharing(appId.value)
  } catch {
    sharing.value = null
  }
}

async function handleSharingChanged() {
  void loadSharing()
  // The address people open the app at follows who can open the app.
  await editorStore.refreshApp(appId.value)
}
</script>

<template>
  <div class="app-page">
    <div v-if="editorStore.isLoading" class="state-container">
      <ProgressSpinner />
      <p>Loading app...</p>
    </div>

    <template v-else-if="app">
      <main class="page">
        <header class="head">
          <AppMark :id="app.id" :name="app.name" :image-url="app.thumbnailUrl" :size="52" />
          <div class="head-text">
            <div class="title-line">
              <h1>{{ app.name }}</h1>
              <span v-if="transition" class="health health--busy" role="status" data-testid="app-health"><i class="pi pi-spin pi-spinner" aria-hidden="true"></i>{{ transition }}</span>
              <span v-else-if="needsApproval && health === 'healthy'" class="health health--stopped" data-testid="app-health"><span class="dot" aria-hidden="true"></span>needs approval</span>
              <span v-else class="health" :class="`health--${health}`" data-testid="app-health"><span class="dot" aria-hidden="true"></span>{{ health }}</span>
              <button v-if="access && app.canUpdate !== false" type="button" class="pill--access" title="Change who can open it" data-testid="app-access" @click="showShareDialog = true">{{ access }}</button>
              <span v-else-if="access" class="pill--access" data-testid="app-access">{{ access }}</span>
            </div>
            <p v-if="app.summary" class="summary">{{ app.summary }}</p>
          </div>
          <div class="head-actions">
            <PinToHomeButton :app-id="app.id" :app-name="app.name" />
            <Button v-if="kind !== 'tool' && app.canUpdate !== false" :disabled="deleting" label="Share" icon="pi pi-share-alt" severity="secondary" outlined data-testid="share-app" @click="showShareDialog = true" />
            <template v-if="kind === 'tool'">
              <Button
                v-if="app.canUpdate !== false"
                label="Run now"
                icon="pi pi-play"
                :loading="starting"
                :disabled="actions.length === 0 || deleting"
                :title="actions.length === 0 ? 'No action is available. Deploy the app and bring its Runner online.' : undefined"
                data-testid="run-now"
                @click="toggleRunMenu"
              />
              <Menu ref="actionMenu" :model="runMenu" popup />
            </template>
            <template v-else-if="kind === 'api'">
              <Button v-if="apiReferenceUrl" as="a" :href="apiReferenceUrl" target="_blank" rel="noopener noreferrer" label="API reference" severity="secondary" outlined />
              <Button label="Copy address" icon="pi pi-copy" :disabled="!address || deleting" data-testid="copy-address" @click="copyAddress" />
            </template>
            <Button v-else-if="openAppUrl" label="Open app" icon="pi pi-external-link" class="open-app" :disabled="deleting" data-testid="open-app" @click="openApp" />
            <Button icon="pi pi-ellipsis-h" severity="secondary" outlined aria-label="More actions" aria-haspopup="true" :disabled="deleting" data-testid="more-actions" @click="moreMenu?.toggle($event)" />
            <Menu ref="moreMenu" :model="moreItems" popup class="more-menu">
              <template #item="{ item, props: itemProps }">
                <a v-if="!item.separator" v-bind="itemProps.action" :style="item.class ? { color: 'var(--danger, #b42318)' } : undefined" :data-testid="`more-${String(item.text).toLowerCase().replace(/[^a-z]/g, '')}`">
                  <span :class="item.icon" aria-hidden="true" />
                  <span class="more-text"><span>{{ item.text }}</span><small v-if="item.hint">{{ item.hint }}</small></span>
                </a>
              </template>
            </Menu>
          </div>
        </header>

        <div class="tabs" role="tablist" aria-label="App sections">
          <button
            v-for="tab in tabs"
            :key="tab.key"
            type="button"
            role="tab"
            class="tab"
            :class="{ on: activeView === tab.key }"
            :aria-selected="activeView === tab.key"
            @click="handleNavigation(tab.key)"
          >{{ tab.label }}<span v-if="tab.badge" class="tab-badge" :aria-label="`${tab.badge} waiting for approval`" data-testid="admin-tab-badge">{{ tab.badge }}</span></button>
        </div>

        <AppOverview
          v-if="shownView === 'overview'"
          :app="app"
          :targets="deploymentTargets"
          :executions="executions"
          :schedules="schedules"
          :actions="actions"
          :address="address"
          :sharing="sharing"
          :waiting-permissions="waitingPermissions"
          :approval-waits="approvalWaits"
          :is-administrator="isAdministrator"
          :deciding="approvingPermission"
          @decide-permission="decidePermission"
          @navigate="handleNavigation"
          @paused-changed="editorStore.refreshApp(appId)"
          @work-started="workStarted"
          @work-ended="workEnded"
          @targets-changed="refreshTargets"
          @executions-changed="refreshExecutions"
        />
        <AppActions
          v-else-if="shownView === 'actions'"
          :app-id="app.id"
          :paused="!!app.isPaused"
          :can-update="canManage"
          :actions="actions"
          :schedules="schedules"
          :executions="executions"
          @navigate="handleNavigation"
          @changed="loadWhatItDoes"
        />
        <AppActivity
          v-else-if="shownView === 'activity'"
          :app-id="app.id"
          :executions="executions"
          :live-output-available="liveOutputAvailable"
          :live-logs="runtimeLogs"
          :refresh-key="activityRefresh"
          :deploy-target="kind === 'tool' ? null : liveTarget"
          :setting-names="(app.application?.settings ?? []).map((item) => item.name)"
          :secret-names="(app.application?.secrets ?? []).map((item) => item.name)"
          :app-name="app.name"
          :version="app.installedFromCommit?.slice(0, 7)"
        />
        <AppDocsTab v-else-if="shownView === 'docs'" :app-id="app.id" :description="app.description" :version="app.installedFromCommit?.slice(0, 7)" :application="app.application" @navigate="handleNavigation" />
        <AppSourceTab v-else-if="shownView === 'source'" :app-id="app.id" :definition="app.application" :can-update="app.canUpdate !== false" @work-started="workStarted" @work-ended="workEnded" />
        <AppSecrets
          v-else-if="shownView === 'secrets'"
          :app-id="app.id"
          :declared="app.application?.secrets"
          :setting-names="(app.application?.settings ?? []).map((item) => item.name)"
        />
        <AppDomainTab
          v-else-if="shownView === 'domain'"
          :app-id="app.id"
          :app-name="app.name"
          :is-public="isPublicApp"
          :public-host="publicHost"
          @share="showShareDialog = true"
        />
        <AppStoreListing
          v-else-if="shownView === 'store'"
          :app="app"
          :sharing="sharing"
          @changed="handleSharingChanged"
          @share="showShareDialog = true"
        />
        <AppBackupsTab v-else-if="shownView === 'backups'" :app-id="app.id" :app-name="app.name" />
        <AppFilesTab v-else-if="shownView === 'files'" :app-id="app.id" />
        <AppSettingsPage v-else-if="shownView === 'settings'" :app="app" />
        <AppAdminTab
          v-else-if="shownView === 'admin'"
          :app-id="app.id"
          :app-name="app.name"
          @permissions-changed="permissionsChanged"
        />
      </main>

      <Dialog v-model:visible="pauseDialog" modal header="Pause this app?" :style="{ width: 'min(30rem, 94vw)' }">
        <p class="pause-text" data-testid="pause-explanation">{{ pauseExplanation }} Visitors see a paused page until you resume it.</p>
        <label v-if="isAdministrator" class="pause-reason">Reason (the owner sees it)
          <Textarea v-model="pauseReason" rows="2" auto-resize maxlength="500" placeholder="Optional" data-testid="pause-reason" />
        </label>
        <template #footer>
          <Button label="Cancel" severity="secondary" text @click="pauseDialog = false" />
          <Button label="Pause app" icon="pi pi-pause" severity="danger" :loading="pauseBusy" data-testid="pause-confirm" @click="setPaused(true)" />
        </template>
      </Dialog>

      <ShareDialog
        v-model:visible="showShareDialog"
        :app-id="app.id"
        :app-name="app.name"
        @changed="handleSharingChanged"
        @open="openFromShare"
      />
    </template>

    <div v-else class="state-container">
      <i class="pi pi-exclamation-triangle"></i>
      <p>{{ editorStore.error || 'App not found' }}</p>
      <Button label="Back to apps" @click="router.push('/apps')" />
    </div>
  </div>
</template>

<style scoped>
.app-page {
  height: calc(100vh - 64px);
  overflow-y: auto;
  background: var(--app-bg);
}

.page {
  display: flex;
  flex-direction: column;
  gap: 18px;
  max-width: 1080px;
  margin: 0 auto;
  padding: 28px clamp(16px, 4vw, 48px) 48px;
  box-sizing: border-box;
}


.head {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 16px;
}

.head-text {
  flex: 1 1 260px;
  min-width: 0;
}

.title-line {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px;
}

h1 {
  margin: 0;
  font-family: var(--display);
  font-size: 26px;
  font-weight: 700;
}

.summary {
  margin: 4px 0 0;
  color: var(--ink-soft);
}

.head-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.health {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 3px 10px;
  border-radius: 999px;
  font-size: 13px;
  font-weight: 500;
  color: var(--ink-soft);
  background: var(--panel);
}
.health .dot { width: 8px; height: 8px; border-radius: 50%; background: var(--ink-soft); }
.health--healthy { color: #166534; background: #dcfce7; }
.health--healthy .dot { background: #16a34a; }
.health--failing { color: #b91c1c; background: #fee2e2; }
.health--failing .dot { background: #dc2626; }
.health--stopped, .health--busy { color: #92400e; background: #fef3c7; }
.health--stopped .dot { background: #d97706; }
:global(.app-dark) .health--healthy { color: #86efac; background: rgba(22, 163, 74, 0.18); }
:global(.app-dark) .health--healthy .dot { background: #4ade80; }
:global(.app-dark) .health--failing { color: #fca5a5; background: rgba(220, 38, 38, 0.2); }
:global(.app-dark) .health--failing .dot { background: #f87171; }
:global(.app-dark) .health--stopped, :global(.app-dark) .health--busy { color: #fcd34d; background: rgba(217, 119, 6, 0.2); }
:global(.app-dark) .health--stopped .dot { background: #fbbf24; }
.pill--access {
  padding: 3px 10px;
  border-radius: 999px;
  font-family: inherit;
  font-size: 13px;
  border: 1px solid var(--line);
  background: none;
  color: var(--ink-soft);
}
button.pill--access { cursor: pointer; }
button.pill--access:hover { background: var(--row-line); }
.head-actions :deep(.p-button-outlined.p-button-secondary) {
  background: var(--paper);
  border-color: var(--line);
  color: var(--ink);
}
.head-actions :deep(.p-button-outlined.p-button-secondary:hover) {
  background: var(--panel);
  border-color: var(--line);
  color: var(--ink);
}
.head-actions :deep(.open-app) { background: var(--ink); border-color: var(--ink); color: var(--paper); }
.more-text { display: flex; flex-direction: column; max-width: 240px; }
.more-text small { color: var(--ink-soft); font-size: 12px; white-space: normal; }
.pause-text { margin: 0 0 12px; }
.pause-reason { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }

.tabs {
  display: flex;
  gap: 4px;
  border-bottom: 1px solid var(--line);
  overflow-x: auto;
  scrollbar-width: none;
  max-width: 100%;
}

.tab {
  flex-shrink: 0;
  white-space: nowrap;
  min-height: 40px;
  padding: 0 14px;
  border: 0;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--ink-soft);
  font: inherit;
  cursor: pointer;
}

.tab-badge { margin-left: 6px; min-width: 18px; padding: 0 6px; border-radius: 999px; background: var(--signal); color: var(--on-signal); font-size: 11px; font-weight: 600; line-height: 18px; display: inline-block; text-align: center; }
.tab.on {
  border-bottom-color: var(--signal);
  color: var(--ink);
  font-weight: 600;
}

.state-container {
  display: flex;
  align-items: center;
  justify-content: center;
  flex-direction: column;
  gap: 1rem;
  height: 100%;
}
</style>
