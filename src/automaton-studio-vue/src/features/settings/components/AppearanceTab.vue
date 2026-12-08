<script setup lang="ts">
import { ref, onMounted, watch } from 'vue'
import InputNumber from 'primevue/inputnumber'
import SelectButton from 'primevue/selectbutton'
import { useToast } from 'primevue/usetoast'
import { useUserSettings } from '@/shared/composables/useUserSettings'

const { theme: themePreference, fontSize, isLoading: settingsLoading, isSaving: settingsSaving, setTheme, setFontSize } = useUserSettings()
const toast = useToast()
const editorFontSize = ref(14)

onMounted(() => { editorFontSize.value = fontSize.value })
watch(fontSize, (size) => { editorFontSize.value = size })

const themeOptions = [
  { label: 'Light', value: 'light', icon: 'pi pi-sun' },
  { label: 'Dark', value: 'dark', icon: 'pi pi-moon' },
  { label: 'System', value: 'system', icon: 'pi pi-desktop' },
]

async function handleThemeChange(newTheme: string | null) {
  if (newTheme) await setTheme(newTheme as 'light' | 'dark' | 'system')
}

/** The editor font size saves as soon as it holds a valid, changed value. */
async function handleFontSize(value: number | null) {
  editorFontSize.value = value ?? editorFontSize.value
  if (value === null || value < 10 || value > 24 || value === fontSize.value) return
  try {
    await setFontSize(value)
  } catch (err) {
    console.error('Failed to save editor settings:', err)
    toast.add({ severity: 'error', summary: 'Save Failed', detail: 'Could not save editor settings.', life: 5000 })
  }
}

</script>

<template>
  <div class="appearance-tab" data-testid="appearance-tab">
    <section class="studio-card" aria-labelledby="appearance-title">
      <h2 id="appearance-title" class="card-title">Appearance</h2>
      <div class="field">
        <label>Theme</label>
        <SelectButton
          :model-value="themePreference"
          :options="themeOptions"
          option-label="label"
          option-value="value"
          :allow-empty="false"
          :disabled="settingsSaving"
          @update:model-value="handleThemeChange"
        >
          <template #option="{ option }"><i :class="option.icon" class="mr-2"></i><span>{{ option.label }}</span></template>
        </SelectButton>
        <small class="studio-muted">Saves when you pick one. System follows your device.</small>
      </div>
      <div class="field">
        <label for="editorFontSize">Editor font size</label>
        <InputNumber
          id="editorFontSize"
          :model-value="editorFontSize"
          :min="10"
          :max="24"
          show-buttons
          button-layout="horizontal"
          suffix=" px"
          :step="1"
          class="font-size"
          :disabled="settingsSaving || settingsLoading"
          @update:model-value="handleFontSize"
        >
          <template #incrementbuttonicon><i class="pi pi-plus" /></template>
          <template #decrementbuttonicon><i class="pi pi-minus" /></template>
        </InputNumber>
        <small class="studio-muted">10 to 24 px, used in code editors. Saves when you change it.</small>
      </div>
    </section>
  </div>
</template>

<style scoped>
.appearance-tab { display: flex; flex-direction: column; }
.card-title { margin: 0; font-family: var(--display); font-size: 16px; font-weight: 600; color: var(--ink); }
.field { display: flex; flex-direction: column; gap: 6px; }
.field label { font-weight: 500; }
.font-size { width: 10rem; }
</style>
