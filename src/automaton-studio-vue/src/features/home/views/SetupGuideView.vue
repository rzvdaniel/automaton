<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import Button from 'primevue/button'
import BackupKeyStep from '@/features/install/components/BackupKeyStep.vue'
import BackupStoragePanel from '@/features/install/components/BackupStoragePanel.vue'
import SmtpSettingsForm from '@/features/install/components/SmtpSettingsForm.vue'
import TwoFactorSection from '@/features/settings/components/TwoFactorSection.vue'
import InvitePeopleDialog from '@/features/people/components/InvitePeopleDialog.vue'
import { organizationsService } from '@/features/organizations/services/organizationsService'
import type { OrganizationListItem } from '@/features/organizations/types'
import { useSetupGuide } from '../composables/useSetupGuide'

const docs: Record<string, { label: string; href: string }> = {
  email: { label: 'How to get an email provider and prepare your domain', href: 'https://automaton.monster/docs/email' },
  'off-site': { label: 'Which storage works, and how to get a key', href: 'https://automaton.monster/docs/backup-restore' },
  people: { label: 'What each role can do', href: 'https://automaton.monster/docs/studio-tour' },
}

const docOf = (id: string) => docs[id]
const route = useRoute()
const router = useRouter()
const { guide, load, refresh, setHidden, setNotNeeded } = useSetupGuide()
const busy = ref(false)
const showInvite = ref(false)
const teams = ref<OrganizationListItem[]>([])

const requested = computed(() => (typeof route.params.step === 'string' ? route.params.step : ''))
const current = computed(() => {
  const steps = guide.value?.steps ?? []
  return steps.find((step) => step.id === requested.value) ?? steps.find((step) => step.state === 'open') ?? steps[0]
})
const index = computed(() => guide.value?.steps.findIndex((step) => step.id === current.value?.id) ?? 0)
const mark = (state: string, i: number) => (state === 'done' ? '✓' : state === 'notNeeded' ? '–' : String(i + 1))

onMounted(async () => {
  await load()
  teams.value = await organizationsService.listOrganizations().catch(() => [])
})

function open(id: string) {
  void router.replace({ name: 'setup-guide', params: { step: id }, query: route.query })
}

function leave() {
  const next = typeof route.query.next === 'string' && route.query.next.startsWith('/') ? route.query.next : '/'
  void router.push(next)
}

async function run(action: () => Promise<void>) {
  busy.value = true
  try { await action() } finally { busy.value = false }
}

async function moveOn() {
  await refresh()
  const next = guide.value?.steps.find((step) => step.state === 'open')
  if (next) open(next.id)
  else leave()
}

const finishLater = () => run(async () => { await setHidden(true); leave() })
const skip = () => run(async () => { if (current.value) { await setNotNeeded(current.value.id, true); await moveOn() } })
const nextStep = () => { const steps = guide.value?.steps ?? []; if (steps.length) open(steps[(index.value + 1) % steps.length]!.id) }
</script>

<template>
  <div v-if="guide && current" class="guide" data-testid="setup-guide-page">
    <div class="guide-head">
      <div class="guide-grow">
        <h1 class="guide-title">Set up your server</h1>
        <p class="guide-soft">Six short steps. You can stop at any time and finish later from Home.</p>
      </div>
      <Button label="Finish later" text severity="secondary" :disabled="busy" data-testid="setup-finish-later" @click="finishLater" />
    </div>
    <div class="guide-card">
      <aside>
        <div class="guide-bar"><i :style="{ width: `${(guide.doneCount / guide.total) * 100}%` }"></i></div>
        <p class="guide-soft guide-count">{{ guide.doneCount }} of {{ guide.total }} done</p>
        <button
          v-for="(step, i) in guide.steps" :key="step.id" type="button" class="guide-nav" :class="{ cur: step.id === current.id }"
          :data-testid="`guide-nav-${step.id}`" :aria-current="step.id === current.id ? 'step' : undefined" @click="open(step.id)"
        >
          <span class="guide-dot" :class="{ done: step.state === 'done' }" aria-hidden="true">{{ mark(step.state, i) }}</span>
          <span>{{ step.title }}</span>
        </button>
      </aside>
      <section :aria-labelledby="'guide-step-title'" data-testid="guide-step">
        <h2 id="guide-step-title" class="guide-step-title">{{ current.title }}</h2>
        <p v-if="current.state === 'done'" class="guide-ok" data-testid="guide-step-done">✓ Done</p>
        <p v-else-if="current.state === 'notNeeded'" class="guide-soft" data-testid="guide-step-not-needed">Marked as not needed.</p>

        <BackupKeyStep v-if="current.id === 'backup-key'" :key="current.id" :done="current.state === 'done'" @accepted="moveOn" />
        <TwoFactorSection v-else-if="current.id === 'two-factor'" @enabled="moveOn" />
        <SmtpSettingsForm v-else-if="current.id === 'email'" @saved="refresh" />
        <BackupStoragePanel v-else-if="current.id === 'off-site'" :keep="7" :nightly-time="null" :schedule-available="false" hide-schedule @saved="refresh" />
        <div v-else-if="current.id === 'people'" class="guide-stack">
          <p>The person gets an email with a link to join. Without email on this server, use Create with password instead.</p>
          <div><Button label="Invite people" data-testid="guide-invite" @click="showInvite = true" /></div>
          <InvitePeopleDialog v-model:visible="showInvite" :teams="teams" :can-invite-accounts="true" @done="load" />
        </div>
        <div v-else class="guide-stack">
          <p>Install a ready-made app from the catalog, or connect your AI and describe the tool you need. Every app starts private.</p>
          <div><Button label="Open the catalog" @click="router.push('/apps/catalog')" /></div>
        </div>

        <p v-if="docOf(current.id)" class="guide-doc"><a :href="docOf(current.id)?.href" target="_blank" rel="noopener">{{ docOf(current.id)?.label }}</a></p>
        <div class="guide-actions">
          <Button
            v-if="current.canSkip && current.state === 'open'" label="I don't need this" text severity="secondary" :disabled="busy"
            data-testid="guide-skip" @click="skip"
          />
          <Button label="Next step" text severity="secondary" data-testid="guide-next" @click="nextStep" />
        </div>
      </section>
    </div>
  </div>
  <p v-else class="guide-soft" role="status">Loading…</p>
</template>

<style scoped>
.guide { display: grid; gap: 22px; max-width: 1040px; width: 100%; margin: 0 auto; padding: 28px 16px; align-content: start; }
.guide-head { display: flex; gap: 12px; align-items: center; flex-wrap: wrap; }
.guide-grow { flex: 1 1 220px; min-width: 0; }
.guide-title { margin: 0; font: 700 28px/1.15 var(--display); }
.guide-soft { margin: 0; color: var(--ink-soft); font-size: 14px; }
.guide-card { display: grid; grid-template-columns: 250px minmax(0, 1fr); background: var(--paper, var(--surface, #fff)); border: 1px solid var(--line); border-radius: 16px; overflow: hidden; }
aside { padding: 20px; border-right: 1px solid var(--line); }
section { padding: 28px; display: grid; gap: 16px; align-content: start; min-width: 0; }
.guide-bar { height: 6px; border-radius: 9px; background: var(--line); overflow: hidden; }
.guide-bar i { display: block; height: 100%; background: var(--signal); }
.guide-count { margin: 8px 0; }
.guide-nav { width: 100%; display: flex; gap: 10px; align-items: center; text-align: left; padding: 8px; border: 0; border-radius: 10px; background: transparent; color: var(--ink); font: inherit; cursor: pointer; min-height: 44px; }
.guide-nav.cur { background: var(--bg); font-weight: 600; }
.guide-nav:focus-visible { outline: 2px solid var(--signal); outline-offset: 2px; }
.guide-dot { flex: none; width: 26px; height: 26px; border-radius: 50%; border: 2px solid var(--line); display: grid; place-items: center; font-size: 14px; font-weight: 600; }
.guide-dot.done { background: var(--ok, #1f6b4f); border-color: var(--ok, #1f6b4f); color: var(--paper, #fff); }
.guide-step-title { margin: 0; font: 600 22px/1.15 var(--display); }
.guide-ok { margin: 0; color: var(--ok, #1f6b4f); font-weight: 600; }
.guide-stack { display: grid; gap: 12px; }
.guide-stack p, .guide-doc { margin: 0; }
.guide-doc { font-size: 14px; }
.guide-actions { display: flex; gap: 12px; flex-wrap: wrap; }
@media (max-width: 760px) {
  .guide-card { grid-template-columns: minmax(0, 1fr); }
  aside { border-right: 0; border-bottom: 1px solid var(--line); }
  section { padding: 16px; }
}
</style>
