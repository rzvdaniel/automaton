<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Button from 'primevue/button'
import Dialog from 'primevue/dialog'
import InputText from 'primevue/inputtext'
import Password from 'primevue/password'
import { useConfirm } from 'primevue/useconfirm'
import { useToast } from 'primevue/usetoast'
import { isValidSecretName, personalSecretsService, type PersonalSecret } from '../services/personalSecrets.service'

const toast = useToast()
const confirm = useConfirm()

const secrets = ref<PersonalSecret[]>([])
const loading = ref(true)
const showDialog = ref(false)
const saving = ref(false)
const form = ref({ name: 'GIT_ACCESS_TOKEN', value: '', description: '' })

const nameError = computed(() => form.value.name && !isValidSecretName(form.value.name)
  ? 'Capital letters, digits and underscores, not starting with a digit or AUTOMATON_.' : '')
const canSave = computed(() => !!form.value.name && !nameError.value && !!form.value.value && !saving.value)

async function load() {
  loading.value = true
  try {
    secrets.value = await personalSecretsService.list()
  } catch {
    toast.add({ severity: 'error', summary: 'Error', detail: 'Failed to load your personal secrets', life: 5000 })
  } finally {
    loading.value = false
  }
}

function openDialog(name = 'GIT_ACCESS_TOKEN') {
  form.value = { name, value: '', description: '' }
  showDialog.value = true
}

async function save() {
  saving.value = true
  try {
    await personalSecretsService.set(form.value.name, form.value.value, form.value.description)
    showDialog.value = false
    form.value.value = ''
    toast.add({ severity: 'success', summary: 'Saved', detail: `${form.value.name} is saved. Its value is not shown again.`, life: 4000 })
    await load()
  } catch (error: unknown) {
    const message = (error as { response?: { data?: { message?: string } } }).response?.data?.message
    toast.add({ severity: 'error', summary: 'Not saved', detail: message ?? 'Saving failed', life: 5000 })
  } finally {
    saving.value = false
  }
}

function askDelete(name: string) {
  confirm.require({
    message: `Delete ${name}? Apps already installed with it keep their own copy.`,
    header: 'Delete personal secret',
    icon: 'pi pi-exclamation-triangle',
    acceptLabel: 'Delete',
    rejectLabel: 'Cancel',
    accept: async () => {
      await personalSecretsService.remove(name)
      await load()
    },
  })
}

function formatDate(value: string) {
  return new Date(value).toLocaleDateString()
}

onMounted(load)
</script>

<template>
  <section class="personal-secrets" data-testid="personal-secrets">
    <div class="head">
      <p class="studio-muted lede">
        Secrets that belong to you, not to an app. To let an AI install from a private GitHub repository, save a read-only token for it here as
        <code>GIT_ACCESS_TOKEN</code>; use another name when repositories need different tokens. Values are never shown again.
      </p>
      <Button label="Add secret" icon="pi pi-plus" data-testid="personal-secret-add" @click="openDialog()" />
    </div>

    <p v-if="!loading && secrets.length === 0" class="studio-muted empty" data-testid="personal-secrets-empty">No personal secrets yet.</p>

    <div v-else-if="secrets.length > 0" class="table-wrap">
      <table class="secrets" data-testid="personal-secrets-table">
        <thead><tr><th>Name</th><th>Version</th><th>Updated</th><th>Description</th><th></th></tr></thead>
        <tbody>
          <tr v-for="secret in secrets" :key="secret.name">
            <td class="name" data-label="Name"><code>{{ secret.name }}</code></td>
            <td data-label="Version">{{ secret.version }}</td>
            <td data-label="Updated">{{ formatDate(secret.updatedAtUtc) }}</td>
            <td data-label="Description">{{ secret.description }}</td>
            <td class="end">
              <Button label="Replace" size="small" text @click="openDialog(secret.name)" />
              <Button label="Delete" size="small" outlined class="revoke" @click="askDelete(secret.name)" />
            </td>
          </tr>
        </tbody>
      </table>
    </div>

    <Dialog v-model:visible="showDialog" modal header="Add a personal secret" :style="{ width: '520px', maxWidth: '95vw' }">
      <div class="form">
        <label for="personalSecretName" class="font-medium">Name</label>
        <InputText id="personalSecretName" v-model="form.name" class="w-full" autocomplete="off" />
        <small v-if="nameError" class="error">{{ nameError }}</small>
        <label for="personalSecretValue" class="font-medium">Value</label>
        <Password id="personalSecretValue" v-model="form.value" class="w-full" input-class="w-full" :feedback="false" toggle-mask autocomplete="off" />
        <label for="personalSecretDescription" class="font-medium">Description (optional)</label>
        <InputText id="personalSecretDescription" v-model="form.description" class="w-full" autocomplete="off" />
      </div>
      <template #footer>
        <Button label="Cancel" text @click="showDialog = false" />
        <Button label="Save" :disabled="!canSave" :loading="saving" data-testid="personal-secret-save" @click="save" />
      </template>
    </Dialog>
  </section>
</template>

<style scoped>
.head { display: flex; align-items: center; justify-content: space-between; gap: 16px; flex-wrap: wrap; margin-bottom: 12px; }
.lede { margin: 0; flex: 1 1 320px; }
.empty { margin: 0; padding: 16px 0; }
.form { display: flex; flex-direction: column; gap: 8px; }
.error { color: var(--danger, #b42318); }
.table-wrap { overflow-x: auto; }
.secrets { width: 100%; border-collapse: collapse; font-size: 14px; color: var(--ink); }
.secrets th { text-align: left; font-weight: 500; font-size: 12px; color: var(--ink-soft); padding: 8px 12px 8px 0; border-bottom: 1px solid var(--line); white-space: nowrap; }
.secrets td { padding: 10px 12px 10px 0; border-bottom: 1px solid var(--row-line); vertical-align: middle; }
.secrets td.name { font-weight: 600; overflow-wrap: anywhere; }
.secrets td.end { text-align: right; padding-right: 0; white-space: nowrap; }
.secrets code, .lede code { font-family: var(--mono); font-size: 13px; }
.revoke, .revoke :deep(.p-button-label) { color: var(--danger, #b42318); }
.revoke { border-color: var(--danger, #b42318); }

@media (max-width: 640px) {
  .secrets thead { display: none; }
  .secrets, .secrets tbody, .secrets tr, .secrets td { display: block; }
  .secrets tr { padding: 8px 0; border-bottom: 1px solid var(--row-line); }
  .secrets td { display: flex; justify-content: space-between; gap: 1rem; border: 0; padding: 4px 0; text-align: right; }
  .secrets td[data-label]::before { content: attr(data-label); color: var(--ink-soft); font-size: 13px; text-align: left; }
  .secrets td.end { justify-content: flex-end; }
}
</style>
