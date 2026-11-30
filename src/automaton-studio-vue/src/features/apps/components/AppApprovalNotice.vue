<script setup lang="ts">
import { computed } from 'vue'
import Button from 'primevue/button'
import { approvalWaitCount, shortMeaning, waitingPermissionsToName, type ApprovalWaits } from '../utils/approval-waits'

const props = defineProps<{ waits: ApprovalWaits; isAdministrator: boolean }>()
const emit = defineEmits<{ review: [] }>()

const machines = computed(() => props.waits.suspendedMachines.join(', '))
const permissions = computed(() => waitingPermissionsToName(props.waits))
const count = computed(() => approvalWaitCount(props.waits))
</script>

<template>
  <section v-if="count > 0" class="approval" aria-label="Waiting for an administrator" data-testid="approval-notice">
    <div class="approval-copy">
      <strong v-if="count > 1" class="approval-title" data-testid="approval-title">{{ count }} approvals wait for an administrator:
        <template v-if="waits.suspendedMachines.length">host access on {{ machines }}<template v-if="permissions.length">, </template></template>
        <template v-for="(permission, index) in permissions" :key="permission"><code>{{ permission }}</code><template v-if="index < permissions.length - 1">, </template></template>.
      </strong>
      <template v-else-if="waits.suspendedMachines.length">
        <strong class="approval-title" data-testid="approval-title">Host access on {{ machines }} is suspended because the app changed.</strong>
        <span class="approval-body">Actions that run on that machine stop until an administrator approves again.</span>
      </template>
      <template v-else>
        <strong class="approval-title" data-testid="approval-title">This app asks for <code>{{ permissions[0] }}</code> ({{ shortMeaning(permissions[0]!) }}).</strong>
        <span class="approval-body">The parts that need it stay off until an administrator approves.</span>
      </template>
      <span v-if="!isAdministrator" class="approval-body" data-testid="approval-ask">Ask an administrator of this server.</span>
    </div>
    <Button v-if="isAdministrator" label="Review in Admin" class="approval-btn" data-testid="approval-review" @click="emit('review')" />
  </section>
</template>

<style scoped>
.approval { display: flex; flex-wrap: wrap; align-items: center; gap: 16px; padding: 16px 22px; border-radius: 12px; background: color-mix(in srgb, var(--signal) 14%, var(--paper)); border: 1px solid color-mix(in srgb, var(--signal) 32%, var(--paper)); }
.approval-copy { flex: 1 1 320px; min-width: 0; display: flex; flex-direction: column; gap: 4px; font-size: 14px; }
.approval-title { font-size: 15px; color: var(--signal-ink); overflow-wrap: anywhere; }
.approval-body { color: var(--ink); line-height: 1.45; }
.approval code { font-family: var(--mono); font-size: 12px; }
.approval-btn { flex-shrink: 0; }
</style>
