<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import Select from 'primevue/select'
import ToggleSwitch from 'primevue/toggleswitch'
import { installService } from '../services/install.service'
import type { RestoreCheckResult, RestoreCheckStatus } from '../types/install.types'

const check = ref<RestoreCheckStatus | null>(null)
const schedule = ref<string>('weekly')
const busy = ref(false)
const error = ref<string | null>(null)

const schedules = [
  { label: 'Every day', value: 'daily' },
  { label: 'Every week', value: 'weekly' },
  { label: 'Every month', value: 'monthly' },
]

onMounted(load)

async function load() {
  try {
    check.value = await installService.getRestoreCheck()
    schedule.value = check.value.schedule
  } catch {
    check.value = null
  }
}

const dateFormat = new Intl.DateTimeFormat('en-GB', { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', hour12: false })
const formatDate = (iso: string) => dateFormat.format(new Date(iso)).replace(' at ', ', ')

function ago(iso: string | null) {
  if (!iso) return ''
  const hours = Math.floor((Date.now() - new Date(iso).getTime()) / 3600_000)
  if (hours < 1) return 'less than an hour ago'
  return hours < 48 ? `${hours} hour${hours === 1 ? '' : 's'} ago` : `${Math.floor(hours / 24)} days ago`
}

function took(seconds: number | null) {
  if (seconds === null) return ''
  return seconds < 90 ? `${seconds} s` : `${Math.round(seconds / 60)} minutes`
}

const scheduleWords = computed(() => {
  const c = check.value
  if (!c) return ''
  const label = { daily: 'daily', weekly: 'weekly', monthly: 'monthly' }[c.schedule]
  return c.nextRunAt ? `Runs ${label}, next on ${formatDate(c.nextRunAt)}.` : `Runs ${label}.`
})

const state = computed(() => {
  const c = check.value
  if (!c) return 'none'
  if (!c.enabled) return 'off'
  if (!c.triggerAvailable) return 'unscheduled'
  return c.latest?.state ?? 'never'
})

function checked(result: RestoreCheckResult) {
  return result.state === 'proven' ? `${result.tables ?? 0} tables, ${result.apps ?? 0} apps` : (result.message ?? '')
}

async function act(work: () => Promise<void>) {
  busy.value = true
  error.value = null
  try {
    await work()
    await load()
  } catch (e) {
    error.value = (e as { response?: { data?: { error?: string } } }).response?.data?.error ?? 'The change could not be made.'
  } finally {
    busy.value = false
  }
}

const toggle = (enabled: boolean) => act(() => installService.setRestoreCheck(enabled, schedule.value))
const changeSchedule = (value: string) => { schedule.value = value; return act(() => installService.setRestoreCheck(check.value!.enabled, value)) }
const runNow = () => act(() => installService.runRestoreCheck())
</script>

<template>
  <section v-if="check" class="studio-card flex flex-column gap-2" data-test="restore-check">
    <div class="flex align-items-center gap-3 flex-wrap">
      <h2 class="m-0 text-lg">Restore check</h2>
      <label class="flex align-items-center gap-2 ml-auto">
        <ToggleSwitch :model-value="check.enabled" :disabled="busy" input-id="restore-check-on" data-test="restore-switch" @update:model-value="toggle" />
        <span>{{ check.enabled ? 'On' : 'Off' }}</span>
      </label>
    </div>

    <div data-test="restore-state" :data-state="state">
      <template v-if="state === 'proven'">
        <b>Restore proven {{ ago(check.latest!.checkedAt) }}:</b>
        {{ check.latest!.tables ?? 0 }} tables, {{ check.latest!.apps ?? 0 }} apps, restored in {{ took(check.latest!.restoreSeconds) }}.
        {{ scheduleWords }}
      </template>
      <template v-else-if="state === 'failed'">
        <b>The last restore check failed {{ ago(check.latest!.checkedAt) }}:</b> {{ check.latest!.message }} {{ scheduleWords }}
      </template>
      <template v-else-if="state === 'skipped'">
        <b>The last restore check was skipped:</b> {{ check.latest!.message }} {{ scheduleWords }}
      </template>
      <template v-else-if="state === 'off'">Restore check is off. Turn it on to prove your backups restore.</template>
      <template v-else-if="state === 'unscheduled'">The restore check is not scheduled. An administrator can enable it with <code>restore-check.sh --install-timer</code> on the server.</template>
      <template v-else>Not yet proven. {{ scheduleWords }}</template>
    </div>

    <div class="flex align-items-center gap-2 flex-wrap">
      <Select
        :model-value="schedule" :options="schedules" option-label="label" option-value="value" :disabled="busy || !check.enabled"
        aria-label="Restore check schedule" data-test="restore-schedule" @update:model-value="changeSchedule"
      />
      <Button
        label="Check now" class="btn-main" :loading="busy" :disabled="busy || check.requestPending || !check.enabled || !check.triggerAvailable"
        data-test="restore-run" @click="runNow"
      />
      <span v-if="check.requestPending" class="studio-muted" data-test="restore-requested">A check is requested. It starts within moments.</span>
    </div>
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>

    <p class="studio-muted m-0" data-test="restore-fixed-line">
      Proven here: your data restores from the latest backup. Yours to keep: your backup key, your bucket account, and a plan for a replacement server.
    </p>

    <table v-if="check.history.length" class="history" data-test="restore-history">
      <thead><tr><th>Time</th><th>Result</th><th>Checked</th><th>Duration</th></tr></thead>
      <tbody>
        <tr v-for="(row, index) in check.history" :key="index" data-test="restore-history-row">
          <td>{{ row.checkedAt ? formatDate(row.checkedAt) : '' }}</td>
          <td>{{ row.state }}</td>
          <td>{{ checked(row) }}</td>
          <td>{{ took(row.restoreSeconds) }}</td>
        </tr>
      </tbody>
    </table>
  </section>
</template>

<style scoped>
.history { width: 100%; border-collapse: collapse; font-size: 0.9rem; }
.history th, .history td { text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--line); }
</style>
