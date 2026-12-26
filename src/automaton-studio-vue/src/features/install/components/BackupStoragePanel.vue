<script setup lang="ts">
import { onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import { installService } from '../services/install.service'
import type { BackupStorageSummary } from '../types/install.types'

const props = defineProps<{ keep: number; nightlyTime: string | null; scheduleAvailable: boolean; hideSchedule?: boolean }>()
const emit = defineEmits<{ saved: [] }>()

const summary = ref<BackupStorageSummary | null>(null)
const endpoint = ref('')
const bucket = ref('')
const region = ref('')
const accessKey = ref('')
const secretKey = ref('')
const time = ref(props.nightlyTime ?? '03:00')
const keep = ref(props.keep || 7)
const busy = ref(false)
const message = ref<{ severity: 'success' | 'error'; text: string } | null>(null)
const scheduleMessage = ref<{ severity: 'success' | 'error'; text: string } | null>(null)

onMounted(async () => {
  try {
    summary.value = await installService.getBackupStorage()
    endpoint.value = summary.value.endpoint ?? ''
    bucket.value = summary.value.bucket ?? ''
    region.value = summary.value.region ?? ''
  } catch {
    message.value = { severity: 'error', text: 'The storage settings could not be loaded.' }
  }
})

const errorText = (error: unknown, fallback: string) =>
  (error as { response?: { data?: { message?: string; error?: string } } }).response?.data?.message
  ?? (error as { response?: { data?: { error?: string } } }).response?.data?.error ?? fallback

async function saveSchedule() {
  scheduleMessage.value = null
  busy.value = true
  try {
    await installService.setBackupSchedule(keep.value, time.value)
    scheduleMessage.value = { severity: 'success', text: 'Saved. The server applies it within moments.' }
    emit('saved')
  } catch (error) {
    scheduleMessage.value = { severity: 'error', text: errorText(error, 'The schedule could not be saved.') }
  } finally {
    busy.value = false
  }
}

async function saveStorage() {
  message.value = null
  busy.value = true
  try {
    await installService.saveBackupStorage({
      endpoint: endpoint.value.trim(), bucket: bucket.value.trim(), region: region.value.trim(),
      accessKey: accessKey.value.trim(), secretKey: secretKey.value || null, keep: summary.value?.keep ?? 14,
    })
    summary.value = await installService.getBackupStorage()
    accessKey.value = ''
    secretKey.value = ''
    message.value = { severity: 'success', text: 'Storage saved.' }
    emit('saved')
  } catch (error) {
    message.value = { severity: 'error', text: errorText(error, 'The storage could not be saved.') }
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="flex flex-column gap-3">
    <section v-if="!hideSchedule" class="studio-card" data-test="schedule-card">
      <h2 class="m-0 text-xl">Schedule</h2>
      <div class="studio-muted">Applies to every machine, with or without off-site storage.</div>
      <div class="line">
        <div class="field"><label for="backup-time">Nightly time (UTC)</label><input id="backup-time" v-model="time" type="time" data-test="schedule-time"></div>
        <div class="field"><label for="backup-keep">Backups kept</label><input id="backup-keep" v-model.number="keep" type="number" min="3" max="365" data-test="schedule-keep"></div>
        <Button label="Save" class="btn-main" :disabled="busy || !scheduleAvailable" data-test="schedule-save" @click="saveSchedule" />
      </div>
      <Message v-if="!scheduleAvailable" severity="warn" :closable="false">Nightly backups are not set up on this server yet.</Message>
      <Message v-if="scheduleMessage" :severity="scheduleMessage.severity" :closable="false" data-test="schedule-message">{{ scheduleMessage.text }}</Message>
    </section>

    <section class="studio-card" data-test="storage-card">
      <h2 class="m-0 text-xl">Off-site storage</h2>
      <div class="studio-muted">Any S3-compatible storage: Cloudflare R2, Hetzner, Backblaze, AWS. Set it once; every machine uses it.</div>
      <div class="fields">
        <div class="field wide"><label for="storage-endpoint">Endpoint</label><input id="storage-endpoint" v-model="endpoint" placeholder="https://…" data-test="storage-endpoint"></div>
        <div class="field"><label for="storage-bucket">Bucket</label><input id="storage-bucket" v-model="bucket" placeholder="Bucket name" data-test="storage-bucket"></div>
        <div class="field"><label for="storage-region">Region</label><input id="storage-region" v-model="region" placeholder="Region" data-test="storage-region"></div>
        <div class="field"><label for="storage-access">Access key ID</label><input id="storage-access" v-model="accessKey" type="password" autocomplete="off" :placeholder="summary?.accessKeySet ? 'Saved; type to replace' : 'Access key ID'" data-test="storage-access"></div>
        <div class="field"><label for="storage-secret">Secret access key</label><input id="storage-secret" v-model="secretKey" type="password" autocomplete="off" :placeholder="summary?.secretKeySet ? 'Saved; type to replace' : 'Secret access key'" data-test="storage-secret"></div>
      </div>
      <div><Button :label="summary?.configured ? 'Save changes' : 'Save storage'" class="btn-main" :disabled="busy || !summary" data-test="storage-save" @click="saveStorage" /></div>
      <Message v-if="message" :severity="message.severity" :closable="false" data-test="storage-message">{{ message.text }}</Message>
      <div class="studio-muted">
        All machines share this one storage key. Use a key limited to this one bucket: someone who takes over a machine that backs up off-site could delete the off-site backups of every machine.
      </div>
    </section>
  </div>
</template>

<style scoped>
.studio-card { display: flex; flex-direction: column; gap: 8px; }
.line { display: flex; flex-wrap: wrap; gap: 8px 16px; align-items: flex-end; }
.line input { width: 160px; }
.fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 0 16px; max-width: 720px; }
.wide { grid-column: 1 / -1; }
@media (max-width: 560px) { .fields { grid-template-columns: 1fr; } }
.field label { display: block; font-weight: 600; font-size: 14px; margin: 8px 0 4px; }
.field input { width: 100%; min-height: 40px; padding: 0 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--bg); color: var(--ink); font: inherit; }
</style>
