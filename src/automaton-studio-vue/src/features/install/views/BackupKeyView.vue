<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import Card from 'primevue/card'
import Button from 'primevue/button'
import Message from 'primevue/message'
import BackupKeyPaste from '../components/BackupKeyPaste.vue'
import { installService } from '../services/install.service'

const router = useRouter()
const route = useRoute()
const leave = () => router.replace(typeof route.query.next === 'string' ? route.query.next : '/')
const loading = ref(true)
const key = ref('')
const error = ref('')

onMounted(async () => {
  try {
    const value = await installService.getBackupKey()
    if (!value) { await leave(); return }
    key.value = value
  } catch { error.value = 'Studio could not load the backup key. Continue; the Backups page keeps warning until you save it.' }
  finally { loading.value = false }
})

async function copy() {
  await navigator.clipboard.writeText(key.value)
}

function download() {
  const url = URL.createObjectURL(new Blob([`${key.value}\n`], { type: 'text/plain' }))
  const link = document.createElement('a')
  link.href = url
  link.download = 'automaton-backup-key.txt'
  link.click()
  // Revoking at once cancels the download in some browsers.
  setTimeout(() => URL.revokeObjectURL(url), 1000)
}

async function confirm(pasted: string) {
  await installService.confirmBackupKey(pasted)
}

async function accepted() {
  key.value = ''
  await leave()
}
</script>

<template>
  <div class="flex justify-content-center p-4">
    <Card class="w-full" style="max-width: 40rem">
      <template #title>Save your backup key</template>
      <template #content>
        <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
        <div v-if="loading">Loading…</div>
        <div v-else-if="key" class="flex flex-column gap-4">
          <Message severity="warn" :closable="false" data-test="backup-key-warning">
            Your backups are encrypted and cannot be opened without this key. Nobody can recover it for you, not even us.
            It is shown only once; paste it back below; once it matches, the server deletes its copy.
          </Message>
          <pre class="p-3 surface-ground border-round" style="white-space: pre-wrap; word-break: break-all" data-test="backup-key">{{ key }}</pre>
          <div class="flex gap-2">
            <Button label="Copy" icon="pi pi-copy" severity="secondary" data-test="copy-key" @click="copy" />
            <Button label="Download" icon="pi pi-download" severity="secondary" data-test="download-key" @click="download" />
          </div>
          <BackupKeyPaste action-label="Check key and continue" :run="confirm" @accepted="accepted" />
        </div>
        <Button v-else-if="error" label="Continue" @click="leave" />
      </template>
    </Card>
  </div>
</template>
