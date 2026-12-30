<script setup lang="ts">
import { computed, onMounted, reactive } from 'vue'
import Checkbox from 'primevue/checkbox'
import Select from 'primevue/select'
import { appConnectionsService, type AppConnection, type ConnectionOption } from '../services/app-connections.service'

const props = defineProps<{ connections: Array<{ name: string; app: string; offer: string }>; opensToInternet: boolean; disabled: boolean }>()

interface Need { name: string; wanted: string; state: 'loading' | 'failed' | 'ready'; options: ConnectionOption[]; chosen: string | null; approve: boolean }
const needs = reactive<Need[]>(props.connections.map((item) => ({ name: item.name, wanted: item.app, state: 'loading', options: [], chosen: null, approve: false })))
const chosenOf = (need: Need) => need.options.find((option) => option.id === need.chosen)

function choose(need: Need, id: string | null) {
  need.chosen = id
  need.approve = chosenOf(need)?.yours ?? false
}

onMounted(() => Promise.all(needs.map(async (need, index) => {
  try {
    need.options = await appConnectionsService.options(need.wanted, props.connections[index]!.offer)
    const suggested = need.options.filter((option) => option.suggested)
    // Anyone can give an app this name, so only the person's own app is chosen and ticked in advance.
    if (suggested.length === 1 && suggested[0]!.yours) choose(need, suggested[0]!.id)
    need.state = 'ready'
  } catch {
    need.state = 'failed'
  }
})))

/** The offer may have changed since the page showed it; only what was shown is approved. */
const isAsShown = (view: AppConnection, option: ConnectionOption) =>
  view.provider?.id === option.id && view.provider.name === option.name && view.provider.owner === option.owner
  && (view.provider.source ?? '') === (option.source ?? '') && view.app.audience === (props.opensToInternet ? 'internet' : 'me')
  && view.needsAdministrator === option.needsAdministrator
  && (view.summary ?? '') === (option.summary ?? '') && (view.cannot ?? '') === (option.cannot ?? '')
  && JSON.stringify(view.approvalAllows) === JSON.stringify(option.rules)

export interface PickedConnection { name: string; option: ConnectionOption; approve: boolean }

const ready = computed(() => needs.every((need) => need.state !== 'loading'))

/** The choices as the person sees them now; taken when they press Install, before anything is created. */
const picked = (): PickedConnection[] => needs.flatMap((need) => {
  const option = chosenOf(need)
  return option ? [{ name: need.name, option, approve: need.approve && option.canApprove }] : []
})

/** Asks for each picked app and approves the ticked ones; returns the names of the apps for which that did not work. */
async function connect(appId: string, picks: PickedConnection[]): Promise<string[]> {
  const open: string[] = []
  for (const { name, option, approve } of picks) {
    try {
      await appConnectionsService.choose({ app: { id: appId }, name }, option.id)
      if (!approve) continue
      const view = (await appConnectionsService.get(appId)).canUse.find((item) => item.name === name)
      if (view && isAsShown(view, option)) await appConnectionsService.decide(view, true)
      else open.push(option.name)
    } catch {
      open.push(option.name)
    }
  }
  return open
}

defineExpose({ ready, picked, connect })
</script>

<template>
  <section class="connect" data-testid="install-connections">
    <h2>{{ needs.length === 1 ? 'It needs another app' : 'It needs other apps' }}</h2>
    <div v-for="need in needs" :key="need.name" class="need">
      <p v-if="need.state === 'loading'" class="hint">Looking for {{ need.wanted }}…</p>
      <p v-else-if="need.state === 'failed'" class="hint" role="alert">The apps it could use could not be loaded. You can choose one after installing, on the Connections tab.</p>
      <p v-else-if="need.options.length === 0" class="hint" data-testid="install-connection-none">
        <strong>{{ need.wanted }}</strong> is not installed, or you cannot open it. You can install this app now and choose later, on its Connections tab.
      </p>
      <template v-else>
        <Select
          :model-value="need.chosen" :options="need.options" option-label="name" option-value="id" show-clear :placeholder="`Choose the app for ${need.wanted}, or do it later`"
          :aria-label="`The app ${need.name} is for`" :disabled="disabled" data-testid="install-connection-choice"
          @update:model-value="(id: string | null) => choose(need, id)"
        >
          <template #option="{ option }">{{ option.name }}<small class="hint">&nbsp;{{ option.owner ? `of ${option.owner}` : '' }}{{ option.suggested ? ' · fits the request' : '' }}</small></template>
        </Select>
        <template v-if="chosenOf(need)">
          <p v-if="chosenOf(need)!.summary"><strong>It can:</strong> {{ chosenOf(need)!.summary }}</p>
          <p v-if="chosenOf(need)!.cannot"><strong>It cannot:</strong> {{ chosenOf(need)!.cannot }}</p>
          <p class="hint">
            {{ chosenOf(need)!.summary ? `In the words of ${chosenOf(need)!.name}. ` : '' }}Automaton allows only:
            <template v-for="(rule, index) in chosenOf(need)!.rules" :key="rule">{{ index ? ', ' : '' }}<code>{{ rule }}</code></template>.
            Only the address is checked, not what follows a “?” or what is sent along.
          </p>
          <p class="hint">{{ chosenOf(need)!.owner ? `Owner: ${chosenOf(need)!.owner}. ` : '' }}Source: {{ chosenOf(need)!.source ?? 'uploaded, not from a catalog' }}.<template v-if="!chosenOf(need)!.yours"> You do not manage this app: check that it is the one you mean.</template></p>
          <div v-if="chosenOf(need)!.canApprove" class="check">
            <Checkbox v-model="need.approve" :input-id="`approve-connection-${need.name}`" binary :disabled="disabled" />
            <label :for="`approve-connection-${need.name}`">Approve this connection<small class="hint">Without it, the app installs and the request waits.</small></label>
          </div>
          <p v-else class="hint" data-testid="install-connection-who">
            {{ chosenOf(need)!.needsAdministrator ? 'A system administrator must approve it' : `The people who manage ${chosenOf(need)!.name} must approve it` }}; the request waits for them.
          </p>
        </template>
      </template>
    </div>
  </section>
</template>

<style scoped>
.connect { display: flex; flex-direction: column; flex: none; gap: 12px; padding: 16px 18px; border: 1px solid var(--line); border-radius: 14px; background: var(--paper); box-sizing: border-box; }
h2 { margin: 0; font-family: var(--display); font-size: 16px; }
.need { display: flex; flex-direction: column; gap: 6px; font-size: 13px; }
.need + .need { padding-top: 12px; border-top: 1px solid var(--line); }
p { margin: 0; overflow-wrap: anywhere; }
.hint { font-size: 12px; color: var(--ink-soft); }
.check { display: flex; align-items: flex-start; gap: 8px; }
.check small { display: block; }
code { font-family: var(--mono); font-size: 12px; }
</style>
