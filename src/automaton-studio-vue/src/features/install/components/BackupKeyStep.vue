<script setup lang="ts">
import { ref, onMounted } from 'vue'
import Button from 'primevue/button'
import Message from 'primevue/message'
import BackupKeyPaste from './BackupKeyPaste.vue'
import { installService } from '../services/install.service'

const props = defineProps<{ done?: boolean }>()
const emit = defineEmits<{ accepted: [] }>()

const loading = ref(true)
const key = ref('')
const error = ref('')

onMounted(async () => {
  try {
    // The pending probe never 404s, so a server with no key to show logs no failed request.
    key.value = (await installService.isBackupKeyPending()) ? (await installService.getBackupKey()) ?? '' : ''
  } catch { error.value = 'Studio could not load the backup key. Try again later; the Backups page keeps warning until you save it.' }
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

function accepted() {
  key.value = ''
  emit('accepted')
}
</script>

<template>
  <div class="flex flex-column gap-3" data-test="backup-key-step">
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <div v-if="loading">Loading…</div>
    <div v-else-if="key" class="flex flex-column gap-3">
      <Message severity="warn" :closable="false" data-test="backup-key-warning">
        This is the key that opens your encrypted backups. Save it in a password manager now: nobody can recover it for you, not even us.
        Paste it back below; once it matches, the server deletes its copy.
      </Message>
      <pre class="p-3 surface-ground border-round" style="white-space: pre-wrap; word-break: break-all" data-test="backup-key">{{ key }}</pre>
      <div class="flex gap-2">
        <Button label="Copy" icon="pi pi-copy" severity="secondary" data-test="copy-key" @click="copy" />
        <Button label="Download" icon="pi pi-download" severity="secondary" data-test="download-key" @click="download" />
      </div>
      <BackupKeyPaste action-label="Check key and continue" :run="confirm" @accepted="accepted" />
    </div>
    <p v-else-if="props.done" data-test="backup-key-saved">You saved the key and the server deleted its copy, so it can no longer be shown here.</p>
    <p v-else-if="!error" data-test="backup-key-gone">
      The key is no longer on this server, or you may not see it. Only the first system administrator sees it, once, right after the first sign-in. If that person has not saved it, ask them.
    </p>
  </div>
</template>
