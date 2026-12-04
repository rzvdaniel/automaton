<script setup lang="ts">
import { ref, watch } from 'vue'
import { useToast } from 'primevue/usetoast'
import Button from 'primevue/button'
import Dialog from 'primevue/dialog'
import { appsService, type AppSavedVersion } from '../services/apps.service'
import { appActionErrorMessage } from '../utils/app-action-error'

const props = defineProps<{ appId: string; canUpdate: boolean }>()
const emit = defineEmits<{ 'work-started': [label: string]; 'work-ended': [succeeded: boolean] }>()
const toast = useToast()
const versions = ref<AppSavedVersion[]>([])
const busy = ref<number | null>(null)
const open = ref(false)

async function load() {
  const id = props.appId
  try {
    const result = await appsService.listSavedVersions(id)
    if (props.appId === id) versions.value = result
  } catch { versions.value = [] }
}
watch(() => props.appId, load, { immediate: true })

/** Puts the saved files back and redeploys; what is there now is saved as a new version first. */
async function restore(version: AppSavedVersion) {
  if (busy.value !== null) return
  busy.value = version.versionNumber
  emit('work-started', 'restoring…')
  let succeeded = false
  try {
    await appsService.restoreSavedVersion(props.appId, version.versionNumber)
    succeeded = true
    toast.add({ severity: 'success', summary: 'Restoring', detail: 'The saved version is being deployed.', life: 5000 })
    await load()
  } catch (error) {
    toast.add({ severity: 'error', summary: 'Restore failed', detail: appActionErrorMessage(error, 'The version could not be restored.'), life: 8000 })
  } finally {
    busy.value = null
    emit('work-ended', succeeded)
  }
}
const when = (value: string) => new Date(value).toLocaleString()
</script>

<template>
  <div v-if="versions.length" class="versions" data-testid="saved-versions">
    <Button :label="`Saved versions (${versions.length})`" icon="pi pi-history" severity="secondary" size="small" data-testid="saved-versions-open" @click="open = true" />
    <Dialog v-model:visible="open" modal header="Saved versions" :style="{ width: '40rem', maxWidth: '95vw' }" :content-style="{ maxHeight: '70vh', overflowY: 'auto' }">
      <p class="versions__hint">Your files as they were before an update or a restore. Restoring saves the current files first.</p>
      <ul class="versions__list">
        <li v-for="version in versions" :key="version.id" class="versions__row" :data-testid="`saved-version-${version.versionNumber}`">
          <span><strong>{{ version.summary }}</strong> <span class="versions__when">· {{ when(version.createdAt) }}</span></span>
          <Button v-if="canUpdate && version.restorable" label="Restore" severity="secondary" size="small" :loading="busy === version.versionNumber" :disabled="busy !== null" data-testid="saved-version-restore" @click="restore(version)" />
        </li>
      </ul>
    </Dialog>
  </div>
</template>

<style scoped>
.versions__hint, .versions__when { color: var(--p-text-muted-color); font-size: .85rem; }
.versions__list { list-style: none; margin: .5rem 0 0; padding: 0; display: flex; flex-direction: column; gap: .5rem; }
.versions__row { display: flex; align-items: center; justify-content: space-between; gap: 1rem; padding: .5rem .75rem; border: 1px solid var(--p-content-border-color); border-radius: var(--p-border-radius-md, 6px); }
</style>
