<script setup lang="ts">
import { computed, ref } from 'vue'
import Button from 'primevue/button'
import Dialog from 'primevue/dialog'
import Message from 'primevue/message'
import Select from 'primevue/select'
import { useConfirm } from 'primevue/useconfirm'
import { useToast } from 'primevue/usetoast'
import { appConnectionsService, type AppConnection, type AppConnections } from '../services/app-connections.service'
import { asksForMore, audienceOf, connectionPill, isWaiting } from '../utils/app-connections'
import { formatWhen } from '../utils/app-overview'

const props = defineProps<{ appId: string; state: AppConnections | null; failed: boolean }>()
const emit = defineEmits<{ changed: [] }>()

const SHOWN = 5
const toast = useToast()
const confirm = useConfirm()
const busy = ref(false)
const error = ref('')
const showAll = ref<Record<string, boolean>>({})
const chosen = ref<Record<string, string>>({})
const opened = ref<AppConnection | null>(null)

const sections = computed(() => [
  { key: 'canUse' as const, title: 'This app can use', none: 'No other app.', items: sorted(props.state?.canUse ?? []) },
  { key: 'usedBy' as const, title: 'Apps that can use this one', none: 'No app.', items: sorted(props.state?.usedBy ?? []) },
])
const sorted = (items: AppConnection[]) => [...items].sort((a, b) => Number(isWaiting(b)) - Number(isWaiting(a)))
const requests = computed(() => (props.state?.usedBy ?? []).filter((item) => item.waiting.length > 0))
const unavailable = computed(() => (props.state?.canUse ?? []).filter((item) => item.allowed.length > 0 && item.provider?.available === false))

const keyOf = (item: AppConnection) => `${item.app.id}:${item.name}`
const otherName = (item: AppConnection, section: 'canUse' | 'usedBy') => section === 'usedBy' ? item.app.name : item.provider?.name ?? item.wantedApp
const isAsking = (item: AppConnection) => item.app.id === props.appId

function lastUse(item: AppConnection) {
  if (item.allowed.length === 0) return ''
  return item.lastUsedAtUtc ? `Used ${formatWhen(item.lastUsedAtUtc)}` : 'Not used yet'
}
const title = (item: AppConnection) => item.waiting.length > 0 ? `Let ${item.app.name} use ${item.provider?.name}?` : `${item.app.name} and ${item.provider?.name}`
function decision(item: AppConnection) {
  if (!item.decidedAtUtc) return ''
  return `Last decided ${formatWhen(item.decidedAtUtc)}${item.decidedBy ? ` by ${item.decidedBy}` : ''}`
}

async function run(action: () => Promise<void>, done: string) {
  busy.value = true
  error.value = ''
  try {
    await action()
    opened.value = null
    toast.add({ severity: 'success', summary: done, life: 3000 })
  } catch (caught) {
    opened.value = null
    error.value = (caught as { response?: { data?: { message?: string } } })?.response?.data?.message ?? 'The change could not be saved. Try again.'
  } finally {
    busy.value = false
    emit('changed')
  }
}

const decide = (item: AppConnection, approved: boolean) =>
  run(() => appConnectionsService.decide(item, approved), approved ? 'Connection approved' : 'Request rejected')

function choose(item: AppConnection) {
  const appId = chosen.value[keyOf(item)]
  if (appId) void run(() => appConnectionsService.choose(item, appId), 'App chosen')
}

function askRemove(item: AppConnection) {
  confirm.require({
    header: 'Remove this connection?',
    message: `${item.app.name} can no longer use ${item.provider?.name}. This works at once; using it again needs a new request and approval.`,
    acceptLabel: 'Remove',
    rejectLabel: 'Cancel',
    acceptClass: 'p-button-danger',
    accept: () => void run(() => appConnectionsService.remove(item), 'Connection removed'),
  })
}

function askRenew(item: AppConnection) {
  confirm.require({
    header: 'Give the app a new token?',
    message: `The old token stops at once and ${item.app.name} restarts.`,
    acceptLabel: 'New token',
    rejectLabel: 'Cancel',
    accept: () => void run(() => appConnectionsService.renewToken(item), 'Token renewed'),
  })
}
</script>

<template>
  <div class="connections" data-testid="connections-tab">
    <Message v-if="error" severity="error" :closable="false" data-testid="connections-error">{{ error }}</Message>
    <p v-if="failed" class="hint">The connections could not be loaded. <Button label="Retry" size="small" text @click="emit('changed')" /></p>

    <template v-if="state">
      <div v-for="item in unavailable" :key="`off:${keyOf(item)}`" class="notice" data-testid="connection-unavailable">
        <p><strong>{{ item.provider!.name }} is not running.</strong> {{ item.app.name }} cannot use it until it runs again.</p>
      </div>
      <div v-if="requests.length > 1" class="notice" data-testid="connection-requests">
        <p><strong>{{ requests.length }} apps are waiting for approval.</strong> They are listed first below.</p>
      </div>
      <div v-for="item in requests.length === 1 ? requests : []" :key="`ask:${keyOf(item)}`" class="notice" data-testid="connection-request">
        <p v-if="asksForMore(item)"><strong>{{ item.app.name }} now asks for more.</strong> The earlier approval does not cover it.</p>
        <p v-else><strong>{{ item.app.name }} asks to use this app.</strong> {{ item.summary }}</p>
        <div class="acts">
          <Button :label="item.canApprove ? 'Review and approve' : 'Review'" size="small" :disabled="busy" data-testid="request-review" @click="opened = item" />
          <Button v-if="item.canReject" label="Reject" size="small" severity="secondary" outlined :disabled="busy" data-testid="request-reject" @click="decide(item, false)" />
        </div>
      </div>

      <section v-for="section in sections" :key="section.key" class="card" :class="{ 'card--line': section.items.length === 0 }" :data-testid="`connections-${section.key}`">
        <h2>{{ section.title }}<template v-if="section.items.length"> ({{ section.items.length }})</template></h2>
        <p v-if="section.items.length === 0" class="hint">{{ section.none }}</p>
        <div v-for="item in showAll[section.key] ? section.items : section.items.slice(0, SHOWN)" :key="keyOf(item)" class="item" data-testid="connection">
          <strong class="name">{{ otherName(item, section.key) }}</strong>
          <span class="hint">{{ item.summary ?? item.offer }}</span>
          <span class="hint">{{ lastUse(item) }}</span>
          <span class="pill" :class="`pill--${connectionPill(item).tone}`">{{ connectionPill(item).label }}</span>
          <span class="acts end">
            <template v-if="item.status === 'choose-app'">
              <template v-if="item.choices.length > 0">
                <Select
                  v-model="chosen[keyOf(item)]" :options="item.choices" option-label="name" option-value="id" placeholder="Choose the app" size="small"
                  :aria-label="`The app ${item.name} is for`" data-testid="connection-choice"
                >
                  <template #option="{ option }">{{ option.name }}<small v-if="option.suggested" class="hint">&nbsp;fits the request</small></template>
                </Select>
                <Button label="Ask" size="small" :disabled="busy || !chosen[keyOf(item)]" title="Sends the request; the app restarts" data-testid="connection-choose" @click="choose(item)" />
              </template>
            </template>
            <template v-else>
              <Button
                :label="item.waiting.length > 0 && item.canApprove ? 'Review' : 'Details'" size="small" :text="!(item.waiting.length > 0 && item.canApprove)" :disabled="busy"
                :aria-label="`Details of ${otherName(item, section.key)}`" data-testid="connection-open" @click="opened = item"
              />
              <Button v-if="item.waiting.length > 0 && item.canReject" label="Reject" size="small" severity="secondary" outlined :disabled="busy" @click="decide(item, false)" />
              <Button v-else label="Remove" size="small" severity="secondary" outlined :disabled="busy" :title="decision(item) || undefined" data-testid="connection-remove" @click="askRemove(item)" />
            </template>
          </span>
        </div>
        <Button
          v-if="section.items.length > SHOWN" :label="showAll[section.key] ? 'Show fewer' : `Show all ${section.items.length}`" size="small" text class="more"
          data-testid="connections-all" @click="showAll[section.key] = !showAll[section.key]"
        />
      </section>
      <p class="hint">Apps cannot reach each other unless connected here. An app that is public can still be opened by anyone.</p>
    </template>

    <Dialog
      :visible="opened !== null" modal :header="opened ? title(opened) : ''" :style="{ width: 'min(34rem, 94vw)' }"
      @update:visible="(visible: boolean) => { if (!visible) opened = null }"
    >
      <div v-if="opened" class="review" data-testid="connection-review">
        <p v-if="opened.summary"><strong>It can:</strong> {{ opened.summary }}</p>
        <p v-if="opened.cannot"><strong>It cannot:</strong> {{ opened.cannot }}</p>
        <p v-if="opened.summary" class="hint">In the words of {{ opened.provider?.name }}. What Automaton enforces is this list:</p>
        <template v-for="part in [
          { title: 'Allowed now', rules: opened.allowed },
          { title: 'Waiting for approval', rules: opened.waiting },
          { title: 'Rejected before', rules: opened.declined },
        ]" :key="part.title">
          <div v-if="part.rules.length > 0">
            <h3>{{ part.title }}</h3>
            <ul class="rules"><li v-for="rule in part.rules" :key="rule"><code>{{ rule }}</code></li></ul>
          </div>
        </template>
        <p class="hint">Only the address is checked, not what follows a “?” or what is sent along.</p>
        <h3>About {{ opened.app.name }}</h3>
        <dl>
          <template v-if="opened.app.owner"><dt>Owner</dt><dd>{{ opened.app.owner }}</dd></template>
          <dt>Who can open it</dt><dd>{{ audienceOf(opened.app) }}</dd>
          <template v-if="opened.app.address"><dt>Address</dt><dd>{{ opened.app.address }}</dd></template>
          <dt>Source</dt><dd>{{ opened.app.source ?? 'Uploaded, not from a catalog' }}</dd>
          <dt>Also uses</dt><dd>{{ opened.alsoUses.length ? opened.alsoUses.join(', ') : 'No other app' }}</dd>
        </dl>
        <p v-if="decision(opened)" class="hint">{{ decision(opened) }}.</p>
        <p v-if="opened.waiting.length > 0 && !opened.canApprove" class="hint" data-testid="connection-who">
          {{ opened.needsAdministrator ? 'Only a system administrator can approve it.' : `The people who manage ${opened.provider?.name} decide.` }}
        </p>
        <p v-else-if="opened.waiting.length > 0" class="hint">
          You can remove this at any time.<template v-if="opened.needsAdministrator"> Only a system administrator can approve it.</template>
        </p>
      </div>
      <template #footer>
        <Button v-if="opened && isAsking(opened)" label="New token" severity="secondary" text :disabled="busy" data-testid="connection-renew" @click="askRenew(opened)" />
        <Button v-if="opened && opened.waiting.length > 0 && opened.allowed.length > 0" label="Remove" severity="danger" text :disabled="busy" title="Also ends what was approved before" data-testid="review-remove" @click="askRemove(opened)" />
        <Button :label="opened?.canApprove && opened.waiting.length > 0 ? 'Not now' : 'Close'" severity="secondary" text @click="opened = null" />
        <Button v-if="opened?.canApprove && (opened.waiting.length > 0 || opened.declined.length > 0)" label="Approve" :loading="busy" data-testid="connection-approve" @click="decide(opened, true)" />
      </template>
    </Dialog>
  </div>
</template>

<style scoped>
.connections { display: flex; flex-direction: column; gap: 16px; }
.card { display: flex; flex-direction: column; padding: 20px; border: 1px solid var(--line); border-radius: var(--radius-card); background: var(--paper); }
.card--line { flex-direction: row; flex-wrap: wrap; align-items: baseline; gap: 4px 16px; }
h2 { margin: 0; font-size: 16px; font-weight: 600; }
h3 { margin: 0 0 4px; font-size: 14px; font-weight: 600; }
.hint { margin: 0; color: var(--ink-soft); font-size: 13px; }
.notice { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px 16px; padding: 14px 20px; border-radius: 12px; background: color-mix(in srgb, var(--signal) 14%, var(--paper)); border: 1px solid color-mix(in srgb, var(--signal) 32%, var(--paper)); }
.notice p { margin: 0; flex: 1 1 260px; overflow-wrap: anywhere; }
.acts { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
.item { display: grid; grid-template-columns: minmax(0, 1.1fr) minmax(0, 1.4fr) minmax(0, 0.8fr) 120px 240px; gap: 4px 12px; align-items: center; padding: 10px 0; border-bottom: 1px solid var(--row-line); }
.item:last-of-type { border-bottom: 0; }
.name, .item .hint { overflow-wrap: anywhere; }
.end { justify-content: flex-end; }
.pill { justify-self: start; padding: 2px 10px; border: 1px solid var(--line); border-radius: 999px; font-size: 12px; white-space: nowrap; }
.pill--ok { border-color: var(--ok); color: var(--ok); }
.pill--warn { border-color: var(--signal); color: var(--signal-ink); }
.pill--quiet { color: var(--ink-soft); }
.more { align-self: flex-start; }
.review { display: flex; flex-direction: column; gap: 12px; overflow-wrap: anywhere; }
.review p { margin: 0; }
.rules { margin: 0; padding-left: 18px; }
code { font-family: var(--mono); font-size: 13px; }
dl { display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 4px 16px; margin: 0; font-size: 14px; }
dt { color: var(--ink-soft); }
dd { margin: 0; }
@media (max-width: 760px) {
  .item { grid-template-columns: minmax(0, 1fr) auto; }
  .item > .hint, .item > .end { grid-column: 1 / -1; }
  .item > .name { grid-area: 1 / 1; }
  .item > .pill { grid-area: 1 / 2; }
  .end { justify-content: flex-start; }
}
</style>
