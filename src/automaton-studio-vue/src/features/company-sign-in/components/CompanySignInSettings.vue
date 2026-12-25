<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import {
  companySignInService, goTo, type CompanySettingsView, type CompanyState,
} from '../services/companySignIn.service'

const state = ref<CompanyState | null>(null)
const provider = ref('Microsoft')
const tenant = ref('')
const clientId = ref('')
const secret = ref('')
const busy = ref(false)
const error = ref<string | null>(null)
const confirmingOff = ref(false)
const testOutcome = ref<string | null>(new URLSearchParams(window.location.search).get('test'))

const working = computed(() => state.value?.working ?? null)
const waiting = computed(() => state.value?.waiting ?? null)
const shown = computed(() => waiting.value ?? working.value)
const redirectUrls = computed(() => [
  { id: 'signin', label: 'Sign-in redirect URL', url: state.value?.signInRedirectUrl ?? '' },
  { id: 'test', label: 'Test redirect URL', url: state.value?.testRedirectUrl ?? '' },
])
const tenantLabel = computed(() => (provider.value === 'Google' ? 'Domain' : 'Tenant ID'))
const peopleToUnlink = computed(() => waiting.value?.peopleToUnlink ?? 0)
const testFailed = computed(() => waiting.value?.lastTestPassed === false)
const canSave = computed(() => !busy.value && tenant.value.trim() !== '' && clientId.value.trim() !== '' && secret.value !== '')

function fill(row: CompanySettingsView | null) {
  if (!row) return
  provider.value = row.provider
  tenant.value = row.tenantOrDomain
  clientId.value = row.clientId
}

async function load() {
  state.value = await companySignInService.state()
  fill(shown.value)
}
onMounted(load)

function describe(err: unknown, fallback: string): string {
  const data = (err as { response?: { data?: { error?: string } } })?.response?.data
  return data?.error ?? fallback
}

async function run(action: () => Promise<void>, fallback: string) {
  busy.value = true
  error.value = null
  try {
    await action()
  } catch (err) {
    error.value = describe(err, fallback)
  } finally {
    busy.value = false
  }
}

const save = () => run(async () => {
  await companySignInService.save({ provider: provider.value, tenantOrDomain: tenant.value, clientId: clientId.value, clientSecret: secret.value })
  secret.value = ''
  testOutcome.value = null
  await load()
}, 'Could not save the settings.')

const test = () => run(async () => goTo(await companySignInService.startTest()), 'Could not start the test.')

const setRequire = (require: boolean) => run(async () => {
  await companySignInService.setRequire(require)
  await load()
}, 'Could not change the setting.')

const turnOff = () => run(async () => {
  await companySignInService.turnOff()
  confirmingOff.value = false
  tenant.value = ''
  clientId.value = ''
  await load()
}, 'Could not turn company sign-in off.')

async function copyRedirect(url: string) {
  await navigator.clipboard?.writeText(url)
}

function formatDate(value: string | null): string {
  return value ? new Date(/z$|[+-]\d{2}:\d{2}$/i.test(value) ? value : `${value}Z`).toLocaleString() : ''
}
</script>

<template>
  <div class="company" data-testid="company-sign-in-settings">
    <header class="head">
      <h2 class="title">Company sign-in</h2>
      <span class="state" data-testid="company-state">{{ working ? 'On' : waiting ? 'Waiting for a test' : 'Off' }}</span>
    </header>
    <p class="studio-muted">Let people sign in with their work account.</p>

    <Message v-if="testOutcome === 'passed' && working" severity="success" :closable="false" data-testid="test-passed">The test passed. These settings are in use.</Message>
    <Message v-if="error" severity="error" :closable="false" data-testid="company-error">{{ error }}</Message>
    <Message v-if="testFailed" severity="warn" :closable="false" data-testid="test-failed">
      Test failed: {{ waiting?.lastTestError || 'the provider did not accept the settings' }}. Saved settings are not used until a test passes.
    </Message>

    <fieldset class="providers" :disabled="busy">
      <label><input v-model="provider" type="radio" value="Microsoft" data-testid="provider-microsoft"> Microsoft Entra</label>
      <label><input v-model="provider" type="radio" value="Google" data-testid="provider-google"> Google Workspace</label>
    </fieldset>

    <div class="field">
      <label for="company-tenant">{{ tenantLabel }}</label>
      <InputText id="company-tenant" v-model="tenant" :disabled="busy" />
    </div>
    <div class="field">
      <label for="company-client">Client ID</label>
      <InputText id="company-client" v-model="clientId" :disabled="busy" />
    </div>
    <div class="field">
      <label for="company-secret">Client secret</label>
      <InputText id="company-secret" v-model="secret" type="password" autocomplete="off" :disabled="busy" :placeholder="shown?.secretIsSet ? '•••••••• set. Enter it again to save changes.' : ''" />
    </div>
    <div v-for="redirect in redirectUrls" :key="redirect.id" class="field">
      <label :for="`company-redirect-${redirect.id}`">{{ redirect.label }}</label>
      <div class="row">
        <code :id="`company-redirect-${redirect.id}`" :data-testid="`redirect-url-${redirect.id}`">{{ redirect.url }}</code>
        <Button label="Copy" text size="small" :data-testid="`copy-redirect-${redirect.id}`" @click="copyRedirect(redirect.url)" />
      </div>
    </div>

    <p v-if="peopleToUnlink > 0" class="warning" role="alert" data-testid="unlink-warning">
      Testing these settings will unlink {{ peopleToUnlink }} {{ peopleToUnlink === 1 ? 'person' : 'people' }}: they sign in with the new company and link again.
    </p>

    <label v-if="working" class="require">
      <input type="checkbox" :checked="working.requireForEveryone" :disabled="busy" data-testid="require" @change="setRequire(($event.target as HTMLInputElement).checked)">
      Require company sign-in for everyone except system administrators
    </label>

    <p v-if="working?.lastTestAt && !waiting" class="studio-muted" data-testid="last-test">
      Last test: {{ working.lastTestPassed ? 'passed' : 'failed' }}, {{ formatDate(working.lastTestAt) }}
    </p>

    <div class="actions">
      <Button label="Save" :disabled="!canSave" data-testid="save" @click="save" />
      <Button
        v-if="waiting"
        :label="peopleToUnlink > 0 ? `Test and unlink ${peopleToUnlink}` : testFailed ? 'Test again' : 'Test'"
        outlined :disabled="busy" data-testid="test" @click="test"
      />
      <Button v-if="working || waiting" label="Turn off" severity="danger" outlined :disabled="busy" data-testid="turn-off" @click="confirmingOff = true" />
    </div>

    <div v-if="confirmingOff" class="confirm" role="alert" data-testid="turn-off-confirm">
      <p>Turn company sign-in off? People who signed in with their work account can use their old Automaton passwords again.</p>
      <Button label="Turn off" severity="danger" :disabled="busy" data-testid="confirm-turn-off" @click="turnOff" />
      <Button label="Cancel" text :disabled="busy" @click="confirmingOff = false" />
    </div>
  </div>
</template>

<style scoped>
.company { display: flex; flex-direction: column; gap: 12px; }
.head { display: flex; justify-content: space-between; align-items: baseline; }
.title { margin: 0; font-family: var(--display); font-size: 16px; font-weight: 600; color: var(--ink); }
.state { color: var(--ink-soft); }
.providers { display: flex; gap: 16px; border: 0; padding: 0; margin: 0; }
.field { display: flex; flex-direction: column; gap: 6px; max-width: 480px; }
.field label { font-weight: 500; }
.row { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.row code { overflow-wrap: anywhere; }
.require { display: flex; gap: 8px; align-items: center; }
.warning, .confirm { margin: 0; padding: 10px 12px; border: 1px solid var(--line); border-radius: 8px; color: var(--ink); }
.actions { display: flex; gap: 8px; flex-wrap: wrap; }
</style>
