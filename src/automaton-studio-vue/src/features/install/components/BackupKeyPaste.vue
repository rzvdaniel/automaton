<script setup lang="ts">
import { computed, ref } from 'vue'
import axios from 'axios'
import Button from 'primevue/button'
import Message from 'primevue/message'

const props = defineProps<{ actionLabel: string; run: (key: string) => Promise<void> }>()
const emit = defineEmits<{ accepted: [] }>()

const pasted = ref('')
const busy = ref(false)
const state = ref<'waiting' | 'accepted' | 'rejected' | 'failed'>('waiting')
const message = computed(() => ({
  waiting: 'Waiting for you to paste the key you saved.',
  accepted: 'Key accepted. This is the backup key.',
  rejected: 'This is not the backup key. Copy it again from your password manager and try again.',
  failed: 'Studio could not check the key. Try again.',
})[state.value])

async function submit() {
  busy.value = true
  try {
    await props.run(pasted.value.trim())
    state.value = 'accepted'
    pasted.value = ''
    emit('accepted')
  } catch (error) {
    state.value = axios.isAxiosError(error) && error.response?.status === 400 ? 'rejected' : 'failed'
  } finally { busy.value = false }
}
</script>

<template>
  <div class="flex flex-column gap-2" data-test="key-paste">
    <label for="pasted-backup-key" class="font-bold">Paste the key you saved to check it</label>
    <textarea
      id="pasted-backup-key" v-model="pasted" rows="2" autocomplete="off" spellcheck="false"
      class="p-2 border-round" style="font-family: monospace" data-test="pasted-key"
    />
    <Message :severity="state === 'accepted' ? 'success' : state === 'waiting' ? 'info' : 'error'" :closable="false" data-test="key-state">{{ message }}</Message>
    <div><Button :label="actionLabel" :disabled="!pasted.trim() || busy" :loading="busy" data-test="check-key" @click="submit" /></div>
  </div>
</template>
