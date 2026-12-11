<script setup lang="ts">
import { onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import ToggleSwitch from 'primevue/toggleswitch'
import { installService } from '../services/install.service'
import type { BackupAlertAddresses } from '../types/install.types'

const enabled = ref<boolean | null>(null)
const busy = ref(false)
const error = ref<string | null>(null)
const addresses = ref<BackupAlertAddresses | null>(null)
const webhook = ref('')
const checkIn = ref('')
const note = ref<string | null>(null)
const dateFormat = new Intl.DateTimeFormat(undefined, { day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' })

onMounted(async () => {
  try {
    enabled.value = await installService.getBackupAlerts()
    addresses.value = await installService.getBackupAlertAddresses()
  } catch {
    enabled.value = null
  }
})

async function change(value: boolean) {
  busy.value = true
  error.value = null
  try {
    await installService.setBackupAlerts(value)
    enabled.value = value
  } catch {
    error.value = 'The change could not be made.'
  } finally {
    busy.value = false
  }
}

async function saveAddresses(clear?: 'webhook' | 'checkIn') {
  busy.value = true
  error.value = null
  note.value = null
  try {
    const body = clear ? { [clear]: '' } : { webhook: webhook.value || undefined, checkIn: checkIn.value || undefined }
    await installService.setBackupAlertAddresses(body)
    webhook.value = ''
    checkIn.value = ''
    addresses.value = await installService.getBackupAlertAddresses()
    note.value = 'Saved.'
  } catch (failure) {
    error.value = (failure as { response?: { data?: { message?: string } } }).response?.data?.message ?? 'The change could not be made.'
  } finally {
    busy.value = false
  }
}

async function sendTest() {
  busy.value = true
  error.value = null
  note.value = null
  try {
    await installService.sendBackupTestAlert()
    note.value = 'Test alert sent.'
  } catch (failure) {
    error.value = (failure as { response?: { data?: { message?: string } } }).response?.data?.message ?? 'The test alert could not be sent.'
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section v-if="enabled !== null" class="studio-card flex flex-column gap-2" data-test="backup-alerts">
    <div class="flex align-items-center gap-3 flex-wrap">
      <h2 class="m-0 text-lg">Email when a backup fails</h2>
      <label class="flex align-items-center gap-2 ml-auto">
        <ToggleSwitch :model-value="enabled" :disabled="busy" input-id="backup-alerts-on" data-test="backup-alerts-switch" @update:model-value="change" />
        <span>{{ enabled ? 'On' : 'Off' }}</span>
      </label>
    </div>
    <p class="studio-muted m-0">
      System administrators get one email when a backup or a restore check fails and one when it works again. Turn it off if you watch backups with your own monitoring. It needs email set up for this server.
    </p>
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
  </section>
  <section v-if="enabled !== null && addresses" class="studio-card flex flex-column gap-2" data-test="backup-addresses">
    <h2 class="m-0 text-lg">Webhook and check-in</h2>
    <p class="studio-muted m-0">
      A webhook gets one message when a backup fails, when no new off-site copy has arrived for 26 hours, when the off-site copy cannot be found, and when each works again.
      The check-in address is called after every good backup, so a monitoring service can tell you when the calls stop. Both addresses are kept as secrets and are never shown again.
    </p>
    <div class="field">
      <label for="alerts-webhook">Webhook address</label>
      <input id="alerts-webhook" v-model="webhook" type="password" autocomplete="off" :placeholder="addresses.webhookSet ? 'Saved; type to replace' : 'https://'" data-test="alerts-webhook">
      <Button v-if="addresses.webhookSet" label="Remove" text size="small" :disabled="busy" data-test="alerts-webhook-remove" @click="saveAddresses('webhook')" />
    </div>
    <div class="field">
      <label for="alerts-checkin">Check-in address</label>
      <input id="alerts-checkin" v-model="checkIn" type="password" autocomplete="off" :placeholder="addresses.checkInSet ? 'Saved; type to replace' : 'https://'" data-test="alerts-checkin">
      <Button v-if="addresses.checkInSet" label="Remove" text size="small" :disabled="busy" data-test="alerts-checkin-remove" @click="saveAddresses('checkIn')" />
    </div>
    <div class="flex gap-2 flex-wrap">
      <Button label="Save" :disabled="busy || (!webhook && !checkIn)" data-test="alerts-save" @click="saveAddresses()" />
      <Button label="Send a test alert" severity="secondary" :disabled="busy" data-test="alerts-test" @click="sendTest" />
    </div>
    <div v-if="addresses.offSiteVerifiedAt" class="studio-muted" data-test="alerts-verified">Off-site copy last verified {{ dateFormat.format(new Date(addresses.offSiteVerifiedAt)) }}.</div>
    <Message v-if="note" severity="success" :closable="false" data-test="alerts-note">{{ note }}</Message>
  </section>
</template>

<style scoped>
.field label { display: block; font-weight: 600; font-size: 14px; margin: 8px 0 4px; }
.field input { width: 100%; max-width: 420px; min-height: 40px; padding: 0 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--bg); color: var(--ink); font: inherit; }
</style>
