<script setup lang="ts">
import { onMounted, ref } from 'vue'
import Message from 'primevue/message'
import ToggleSwitch from 'primevue/toggleswitch'
import { installService } from '../services/install.service'

const enabled = ref<boolean | null>(null)
const busy = ref(false)
const error = ref<string | null>(null)

onMounted(async () => {
  try {
    enabled.value = await installService.getBackupAlerts()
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
</template>
