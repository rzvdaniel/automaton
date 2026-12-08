<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import QRCode from 'qrcode'
import Button from 'primevue/button'
import Checkbox from 'primevue/checkbox'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import { useCodeBox } from '@/features/auth/composables/useCodeBox'
import { authService } from '@/features/auth/services/auth.service'

type Step = 'loading' | 'off' | 'setup' | 'saving-codes' | 'on' | 'confirm-disable' | 'confirm-regenerate'

const step = ref<Step>('loading')
const secret = ref('')
const qrDataUrl = ref('')
const code = ref('')
const recoveryCodes = ref<string[]>([])
const saved = ref(false)
const busy = ref(false)
const error = ref<string | null>(null)

const { setBox, focus } = useCodeBox(code, () => step.value === 'setup', () => confirmSetup())

const stateLabel = computed(() => (step.value === 'on' || step.value.startsWith('confirm') ? 'on' : 'off'))

onMounted(async () => {
  try {
    step.value = (await authService.twoFactorEnabled()) ? 'on' : 'off'
  } catch {
    step.value = 'off'
    error.value = 'Could not load the two-factor status.'
  }
})

function failure(err: unknown): string {
  const status = (err as { response?: { status?: number } })?.response?.status
  if (status === 429) return 'Too many tries. Wait a moment and try again.'
  if (status === 400 || status === 401) return 'Code not accepted.'
  return 'Something went wrong. Please try again.'
}

async function run(action: () => Promise<void>) {
  if (busy.value) return
  busy.value = true
  error.value = null
  try {
    await action()
  } catch (err) {
    error.value = failure(err)
  } finally {
    busy.value = false
    if (step.value === 'setup' || step.value.startsWith('confirm')) void focus(!!error.value)
  }
}

function go(next: Step) {
  step.value = next
  code.value = ''
  error.value = null
  if (!busy.value && next.startsWith('confirm')) void focus()
}

const startSetup = () => run(async () => {
  const started = await authService.startTwoFactorEnrolment()
  secret.value = started.secret
  qrDataUrl.value = await QRCode.toDataURL(started.otpAuthUri, { margin: 1, width: 192 })
  go('setup')
})

const confirmSetup = () => run(async () => {
  recoveryCodes.value = await authService.confirmTwoFactorEnrolment(code.value.trim())
  saved.value = false
  go('saving-codes')
})

const regenerate = () => run(async () => {
  recoveryCodes.value = await authService.regenerateRecoveryCodes(code.value.trim())
  saved.value = false
  go('saving-codes')
})

const disable = () => run(async () => {
  await authService.disableTwoFactor(code.value.trim())
  go('off')
})

function finishSaving() {
  recoveryCodes.value = []
  secret.value = ''
  qrDataUrl.value = ''
  go('on')
}
</script>

<template>
  <section class="studio-card" aria-labelledby="two-factor-title" data-testid="two-factor-section">
    <h2 id="two-factor-title" class="card-title">Two-factor</h2>
    <p class="studio-muted lede" data-testid="two-factor-state">
      <template v-if="step === 'loading'">Loading…</template>
      <template v-else>Two-factor: {{ stateLabel }}</template>
    </p>
    <Message v-if="error" severity="error" :closable="false" data-testid="two-factor-error">{{ error }}</Message>

    <div v-if="step === 'off'" class="actions left">
      <Button label="Set up two-factor" outlined :loading="busy" data-testid="two-factor-start" @click="startSetup" />
    </div>

    <div v-else-if="step === 'setup'" class="stack" data-testid="two-factor-setup">
      <p class="lede">Scan this code with your authenticator app, or type the key. Then enter the first code it shows.</p>
      <img v-if="qrDataUrl" :src="qrDataUrl" alt="QR code for your authenticator app" width="192" height="192" />
      <code data-testid="two-factor-secret">{{ secret }}</code>
      <label for="two-factor-setup-code">Code</label>
      <InputText id="two-factor-setup-code" :ref="setBox" v-model="code" inputmode="numeric" autocomplete="one-time-code" :disabled="busy" data-testid="two-factor-code" />
      <div class="actions left">
        <Button label="Turn on" :loading="busy" :disabled="busy || !code.trim()" data-testid="two-factor-confirm" @click="confirmSetup" />
        <Button label="Cancel" text :disabled="busy" @click="go('off')" />
      </div>
    </div>

    <div v-else-if="step === 'saving-codes'" class="stack" data-testid="two-factor-codes">
      <Message severity="warn" :closable="false">Save these recovery codes now. They are shown only once, and each works once.</Message>
      <ul class="codes"><li v-for="c in recoveryCodes" :key="c"><code>{{ c }}</code></li></ul>
      <label class="check"><Checkbox v-model="saved" binary input-id="two-factor-saved" data-testid="two-factor-saved" /> I saved them</label>
      <div class="actions left"><Button label="Done" :disabled="!saved" data-testid="two-factor-done" @click="finishSaving" /></div>
    </div>

    <div v-else-if="step === 'on'" class="actions left">
      <Button label="New recovery codes" outlined data-testid="two-factor-regenerate" @click="go('confirm-regenerate')" />
      <Button label="Turn off" severity="danger" outlined data-testid="two-factor-disable" @click="go('confirm-disable')" />
    </div>

    <div v-else-if="step === 'confirm-disable' || step === 'confirm-regenerate'" class="stack" data-testid="two-factor-step-up">
      <p class="lede">
        {{ step === 'confirm-disable' ? 'Enter a current code to turn two-factor off.' : 'Enter a current code to get new recovery codes. The old ones stop working.' }}
      </p>
      <label for="two-factor-current-code">Code</label>
      <InputText id="two-factor-current-code" :ref="setBox" v-model="code" inputmode="numeric" autocomplete="one-time-code" :disabled="busy" data-testid="two-factor-code" />
      <div class="actions left">
        <Button
          :label="step === 'confirm-disable' ? 'Turn off' : 'Get new codes'"
          :loading="busy"
          :disabled="busy || !code.trim()"
          data-testid="two-factor-step-up-submit"
          @click="step === 'confirm-disable' ? disable() : regenerate()"
        />
        <Button label="Cancel" text :disabled="busy" @click="go('on')" />
      </div>
    </div>
  </section>
</template>

<style scoped>
.card-title { margin: 0; font-family: var(--display); font-size: 16px; font-weight: 600; color: var(--ink); }
.lede { margin: 0; }
.stack { display: flex; flex-direction: column; gap: 8px; align-items: flex-start; }
.actions { display: flex; gap: 8px; }
.codes { list-style: none; margin: 0; padding: 0; display: grid; grid-template-columns: repeat(2, max-content); gap: 4px 24px; }
.check { display: flex; align-items: center; gap: 8px; }
</style>
