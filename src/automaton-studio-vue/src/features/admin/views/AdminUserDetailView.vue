<script setup lang="ts">
import PageHead from '@/shared/components/PageHead.vue'
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useToast } from 'primevue/usetoast'
import Button from 'primevue/button'
import Card from 'primevue/card'
import Dialog from 'primevue/dialog'
import InputText from 'primevue/inputtext'
import { useConfirm } from 'primevue/useconfirm'
import ProgressSpinner from 'primevue/progressspinner'
import Tag from 'primevue/tag'
import { useAuthStore } from '@/features/auth/stores/auth.store'
import { companySignInService, type CompanyLinkStatus } from '@/features/company-sign-in/services/companySignIn.service'
import { adminUsersService } from '../services/adminUsersService'
import type { AdminUser } from '../types/admin.types'

const route = useRoute()
const router = useRouter()
const toast = useToast()
const confirm = useConfirm()
const authStore = useAuthStore()

const isLoading = ref(false)
const user = ref<AdminUser | null>(null)

const userId = computed(() => String(route.params.userId || ''))
const isViewingSelf = computed(() => !!user.value && authStore.userId === user.value.id)
const isCurrentUserSystemAdministrator = computed(() => (authStore.user?.roles ?? []).includes('SysAdmin'))
const isTargetSystemAdministrator = computed(() => !!user.value && user.value.roles.includes('SysAdmin'))
const isTargetAdministrator = computed(() => !!user.value && user.value.roles.includes('Admin'))
const isAlreadyAdmin = computed(() => {
  if (!user.value) {
    return false
  }

  return user.value.roles.some((role) => role === 'Admin' || role === 'SysAdmin')
})
const hasAccountActions = computed(() => {
  if (!user.value) {
    return false
  }

  return true
})

const canHardDelete = computed(() =>
  isCurrentUserSystemAdministrator.value && !isViewingSelf.value && !isTargetAdministrator.value && !isTargetSystemAdministrator.value)
const canToggleAccountLock = computed(() => !isViewingSelf.value && !isTargetSystemAdministrator.value)
const canGrantAdmin = computed(() => !isViewingSelf.value && !isAlreadyAdmin.value && isCurrentUserSystemAdministrator.value && !isTargetSystemAdministrator.value)
const accountProtectionMessages = computed(() => {
  if (!user.value) {
    return []
  }

  const messages: string[] = []

  if (isViewingSelf.value) {
    messages.push('You cannot manage your own account from this admin screen.')
  }

  if (isTargetSystemAdministrator.value) {
    messages.push('Protected system administrator account.')
  } else if (isTargetAdministrator.value && !isCurrentUserSystemAdministrator.value) {
    messages.push('Only system administrators can manage administrator accounts.')
  }

  if (!isCurrentUserSystemAdministrator.value) {
    messages.push('Only system administrators can grant administrator access or permanently delete users.')
  }

  return messages.filter((message, index, values) => values.indexOf(message) === index)
})

const companyLink = ref<CompanyLinkStatus | null>(null)

async function loadCompanyLink() {
  companyLink.value = isCurrentUserSystemAdministrator.value && userId.value ? await companySignInService.userStatus(userId.value) : null
}

async function changeCompanyLink(action: () => Promise<void>, fallback: string) {
  actionBusy.value = true
  try {
    await action()
    await loadCompanyLink()
  } catch (error) {
    failure(error, fallback)
  } finally {
    actionBusy.value = false
  }
}

const allowPassword = () => changeCompanyLink(() => companySignInService.setPasswordAllowed(userId.value, true), 'Could not allow password sign-in.')
const withdrawPassword = () => changeCompanyLink(() => companySignInService.setPasswordAllowed(userId.value, false), 'Could not turn password sign-in off.')
const unlinkCompany = () => changeCompanyLink(() => companySignInService.unlink(userId.value), 'Could not unlink this person.')

async function loadUser() {
  if (!userId.value) {
    return
  }

  isLoading.value = true
  try {
    user.value = await adminUsersService.getUser(userId.value)
    await loadCompanyLink()
  } catch {
    toast.add({
      severity: 'error',
      summary: 'Error',
      detail: 'Failed to load user details',
      life: 3000,
    })
  } finally {
    isLoading.value = false
  }
}

function goBack() {
  void router.push({ name: 'admin-users' })
}

function navigateToUsage(to?: { path?: string; name?: string; params?: Record<string, string>; query?: Record<string, string> }) {
  if (!to) {
    return
  }

  void router.push(to)
}

function parseUtcDate(value?: string) {
  if (!value) {
    return null
  }

  const normalizedValue = /z$|[+-]\d{2}:\d{2}$/i.test(value) ? value : `${value}Z`
  const date = new Date(normalizedValue)

  if (Number.isNaN(date.getTime())) {
    return null
  }

  return date
}

function formatDate(value?: string) {
  const date = parseUtcDate(value)
  if (!date || date.getUTCFullYear() <= 1) {
    return '—'
  }

  return date.toLocaleString()
}

function formatProvider(value?: string) {
  switch (value) {
    case 'password':
      return 'Password'
    case 'github':
      return 'GitHub'
    case 'google':
    case 'Google':
      return 'Google'
    case 'microsoft':
    case 'Microsoft':
      return 'Microsoft'
    case 'invitation':
      return 'Invitation'
    case 'adminCreated':
      return 'Admin'
    default:
      return value || 'Password'
  }
}

function statusSeverity(locked: boolean) {
  return locked ? 'danger' : 'success'
}

function verificationSeverity(confirmed: boolean) {
  return confirmed ? 'success' : 'warn'
}

const actionBusy = ref(false)
const showDelete = ref(false)
const deleteInput = ref('')
const showTwoFactorReset = ref(false)
const ownCode = ref('')

function failure(error: unknown, fallback: string) {
  const message = (error as { response?: { data?: { message?: string } } }).response?.data?.message
  toast.add({ severity: 'error', summary: 'Action Failed', detail: message ?? fallback, life: 4000 })
}

async function resendConfirmation() {
  if (!user.value) return
  actionBusy.value = true
  try {
    await adminUsersService.resendConfirmation(user.value.id)
    toast.add({ severity: 'success', summary: 'Confirmation Sent', detail: `Sent a new verification email to ${user.value.email}.`, life: 4000 })
  } catch (error) {
    failure(error, 'Could not resend the verification email.')
  } finally {
    actionBusy.value = false
  }
}

function confirmToggleLock() {
  const target = user.value
  if (!target) return
  const disable = !target.isLocked
  confirm.require({
    message: disable
      ? `Disable ${target.name}? They will not be able to sign in, existing sessions are revoked, and their API keys, CLI and AI connections stop until you enable them again. Apps, runners and data stay intact.`
      : `Enable ${target.name}? They will be able to sign in again.`,
    header: disable ? 'Disable User' : 'Enable User',
    icon: disable ? 'pi pi-ban' : 'pi pi-lock-open',
    acceptLabel: disable ? 'Disable' : 'Enable',
    rejectLabel: 'Cancel',
    accept: async () => {
      actionBusy.value = true
      try {
        await (disable ? adminUsersService.disableUser(target.id) : adminUsersService.enableUser(target.id))
        await loadUser()
      } catch (error) {
        failure(error, `Could not ${disable ? 'disable' : 'enable'} ${target.name}.`)
      } finally {
        actionBusy.value = false
      }
    },
  })
}

async function submitDelete() {
  const target = user.value
  if (!target || deleteInput.value !== 'DELETE') return
  actionBusy.value = true
  try {
    await adminUsersService.hardDeleteUser(target.id, deleteInput.value)
    toast.add({ severity: 'success', summary: 'User Permanently Deleted', detail: `${target.name} was permanently removed.`, life: 4000 })
    showDelete.value = false
    goBack()
  } catch (error) {
    failure(error, `Could not delete ${target.name}.`)
  } finally {
    actionBusy.value = false
  }
}

async function submitTwoFactorReset() {
  const target = user.value
  if (!target || !ownCode.value.trim()) return
  actionBusy.value = true
  try {
    await adminUsersService.resetTwoFactor(target.id, ownCode.value.trim())
    toast.add({ severity: 'success', summary: 'Two-factor Reset', detail: `${target.name} can sign in with the password and set up two-factor again.`, life: 4000 })
    showTwoFactorReset.value = false
    ownCode.value = ''
  } catch (error) {
    failure(error, `Could not reset two-factor for ${target.name}.`)
  } finally {
    actionBusy.value = false
  }
}

function triggerAction(actionLabel: string) {
  const userName = user.value?.name || 'this user'
  toast.add({
    severity: 'info',
    summary: 'Not implemented yet',
    detail: `${actionLabel} is not wired yet for ${userName}.`,
    life: 3000,
  })
}

onMounted(() => {
  void loadUser()
})
</script>

<template>
  <div class="admin-user-detail-view studio-page">
    <PageHead :title="user?.name || 'User details'" line="Profile, security, usage and activity for this account.">
      <Button icon="pi pi-arrow-left" label="People" outlined class="btn-small" @click="goBack" />
    </PageHead>

    <div v-if="isLoading && !user" class="loading-state">
      <ProgressSpinner style="width: 40px; height: 40px" />
    </div>

    <template v-else-if="user">
      <div class="grid">
        <div class="col-12 lg:col-6">
          <Card class="detail-card h-full">
            <template #title>Profile</template>
            <template #content>
              <dl class="detail-list detail-list--compact">
                <div class="detail-item">
                  <dt>Name</dt>
                  <dd>{{ user.name || '—' }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Email</dt>
                  <dd>{{ user.email || '—' }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Username</dt>
                  <dd>{{ user.publicUsername || '—' }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Role</dt>
                  <dd>{{ user.roles.length ? user.roles.join(', ') : 'No roles' }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Registered</dt>
                  <dd>{{ formatDate(user.registeredAtUtc) }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Last Login</dt>
                  <dd>{{ formatDate(user.lastLoginAtUtc) }}</dd>
                </div>
              </dl>
            </template>
          </Card>
        </div>

        <div class="col-12 lg:col-6">
          <Card class="detail-card h-full">
            <template #title>Security</template>
            <template #content>
              <dl class="detail-list detail-list--compact">
                <div class="detail-item">
                  <dt>Email</dt>
                  <dd>
                    <Tag
                      :severity="verificationSeverity(user.emailConfirmed)"
                      :value="user.emailConfirmed ? 'Confirmed' : 'Pending'"
                    />
                  </dd>
                </div>
                <div class="detail-item">
                  <dt>Account</dt>
                  <dd>
                    <Tag
                      :severity="statusSeverity(user.isLocked)"
                      :value="user.isLocked ? 'Locked' : 'Active'"
                    />
                  </dd>
                </div>
                <div class="detail-item">
                  <dt>Failed Logins</dt>
                  <dd>{{ user.accessFailedCount ?? 0 }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Provider</dt>
                  <dd>{{ formatProvider(user.registrationProvider) }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Lockout</dt>
                  <dd>{{ user.isLocked ? 'Yes' : 'No' }}</dd>
                </div>
                <template v-if="companyLink?.linked">
                  <div class="detail-item">
                    <dt>Company account</dt>
                    <dd data-testid="company-linked">Linked</dd>
                  </div>
                  <div class="detail-item">
                    <dt>Password sign-in</dt>
                    <dd data-testid="password-sign-in">{{ companyLink.passwordAllowed || isTargetSystemAdministrator ? 'On' : 'Off' }}</dd>
                  </div>
                </template>
                <div class="detail-item">
                  <dt>MFA</dt>
                  <dd>Not Supported</dd>
                </div>
              </dl>
            </template>
          </Card>
        </div>

        <div class="col-12 lg:col-6">
          <Card class="detail-card detail-card--interactive h-full" @click="navigateToUsage({ name: 'admin-user-apps', params: { userId: user.id }, query: { userName: user.name } })">
            <template #title>Apps</template>
            <template #content>
              <div class="summary-card summary-card--compact">
                <div class="summary-stat-row">
                  <span class="summary-stat">{{ user.appCount.toLocaleString() }}</span>
                  <span class="summary-stat-label">total</span>
                </div>
                <div class="summary-meta">
                  {{ user.publishedAppCount.toLocaleString() }} published • {{ user.privateAppCount.toLocaleString() }} private
                </div>
                <div class="summary-detail">Last: {{ user.lastAppName || '—' }}</div>
              </div>
            </template>
          </Card>
        </div>

        <div v-if="hasAccountActions" class="col-12 lg:col-6">
          <Card class="detail-card h-full">
            <template #title>Actions</template>
            <template #content>
              <div class="actions-grid">
                <Button
                  label="Resend Confirmation"
                  icon="pi pi-envelope"
                  outlined
                  :disabled="actionBusy"
                  v-if="!user.emailConfirmed"
                  @click="resendConfirmation"
                />
                <Button
                  :label="user.isLocked ? 'Unlock Account' : 'Disable Account'"
                  :icon="user.isLocked ? 'pi pi-lock-open' : 'pi pi-ban'"
                  :severity="user.isLocked ? 'success' : 'danger'"
                  outlined
                  :disabled="!canToggleAccountLock || actionBusy"
                  @click="confirmToggleLock"
                />
                <Button
                  v-if="!isViewingSelf"
                  label="Reset two-factor"
                  icon="pi pi-key"
                  outlined
                  data-testid="reset-two-factor"
                  :disabled="actionBusy"
                  @click="ownCode = ''; showTwoFactorReset = true"
                />
                <Button
                  v-if="companyLink?.linked && !companyLink.passwordAllowed && !isTargetSystemAdministrator"
                  label="Allow password sign-in"
                  icon="pi pi-key"
                  outlined
                  data-testid="allow-password"
                  :disabled="actionBusy"
                  @click="allowPassword"
                />
                <Button
                  v-if="companyLink?.linked && companyLink.passwordAllowed && !isTargetSystemAdministrator"
                  label="Turn password sign-in off"
                  icon="pi pi-lock"
                  outlined
                  data-testid="withdraw-password"
                  :disabled="actionBusy"
                  @click="withdrawPassword"
                />
                <Button
                  v-if="companyLink?.linked"
                  label="Unlink"
                  icon="pi pi-link"
                  outlined
                  data-testid="unlink-company"
                  :disabled="actionBusy"
                  @click="unlinkCompany"
                />
                <Button
                  v-if="canHardDelete"
                  label="Delete permanently"
                  icon="pi pi-trash"
                  severity="danger"
                  outlined
                  :disabled="actionBusy"
                  @click="deleteInput = ''; showDelete = true"
                />
                <Button
                  label="Grant Admin"
                  icon="pi pi-shield"
                  outlined
                  :disabled="!canGrantAdmin"
                  @click="triggerAction('Grant admin')"
                />
                <div v-if="accountProtectionMessages.length" class="action-protection-list">
                  <div
                    v-for="message in accountProtectionMessages"
                    :key="message"
                    class="action-protection-item"
                  >
                    {{ message }}
                  </div>
                </div>
              </div>
            </template>
          </Card>
        </div>

        <div class="col-12 lg:col-6">
          <Card class="detail-card h-full">
            <template #title>Activity</template>
            <template #content>
              <dl class="detail-list detail-list--compact">
                <div class="detail-item">
                  <dt>Last Login</dt>
                  <dd>{{ formatDate(user.lastLoginAtUtc) }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Registered</dt>
                  <dd>{{ formatDate(user.registeredAtUtc) }}</dd>
                </div>
                <div class="detail-item">
                  <dt>Notes</dt>
                  <dd>Detailed login history and recent admin actions can be added next.</dd>
                </div>
              </dl>
            </template>
          </Card>
        </div>
      </div>
    </template>

    <Dialog v-model:visible="showTwoFactorReset" modal header="Reset two-factor" :style="{ width: '30rem' }" :breakpoints="{ '640px': '95vw' }">
      <p>
        Reset two-factor sign-in for <strong>{{ user?.name }}</strong>? Their authenticator and recovery codes stop working and their
        other sessions are signed out. They sign in with the password and set up two-factor again. Enter your own current
        authenticator code to confirm.
      </p>
      <InputText v-model="ownCode" placeholder="Your 6-digit code" autocomplete="one-time-code" inputmode="numeric" class="w-full" data-testid="own-code" @keyup.enter="submitTwoFactorReset" />
      <template #footer>
        <Button label="Cancel" text :disabled="actionBusy" @click="showTwoFactorReset = false" />
        <Button label="Reset two-factor" icon="pi pi-key" severity="danger" data-testid="confirm-reset" :loading="actionBusy" :disabled="!ownCode.trim()" @click="submitTwoFactorReset" />
      </template>
    </Dialog>

    <Dialog v-model:visible="showDelete" modal header="Delete user permanently" :style="{ width: '30rem' }" :breakpoints="{ '640px': '95vw' }">
      <p>
        Permanently delete <strong>{{ user?.name }}</strong>? This removes the account if it owns no Automaton resources.
        Intended for test or disposable accounts. Type <strong>DELETE</strong> to continue.
      </p>
      <InputText v-model="deleteInput" placeholder="Type DELETE" autocomplete="off" class="w-full" @keyup.enter="submitDelete" />
      <template #footer>
        <Button label="Cancel" text :disabled="actionBusy" @click="showDelete = false" />
        <Button label="Delete" icon="pi pi-trash" severity="danger" :loading="actionBusy" :disabled="deleteInput !== 'DELETE'" @click="submitDelete" />
      </template>
    </Dialog>
  </div>
</template>

<style scoped>
.admin-user-detail-view {
  display: flex;
  flex-direction: column;
  gap: 1rem;
}

.page-header {
  display: flex;
  justify-content: space-between;
  align-items: flex-start;
  gap: 1rem;
  flex-wrap: wrap;
}

.breadcrumb-row {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  margin-bottom: 0.5rem;
}

.breadcrumb-link {
  padding: 0;
}

.breadcrumb-separator,
.breadcrumb-current,
.page-subtitle,
.detail-list dt,
.status-label {
  color: var(--p-text-muted-color, var(--p-text-color-secondary));
}

.page-title {
  margin: 0;
  font-size: 1.75rem;
  font-weight: 700;
}

.page-subtitle {
  margin: 0.35rem 0 0;
}

.loading-state {
  display: flex;
  justify-content: center;
  padding: 2rem 0;
}

.detail-list {
  display: grid;
  gap: 1rem;
  margin: 0;
}

.detail-list--compact {
  gap: 0.75rem;
}

.detail-item {
  display: grid;
  gap: 0.3rem;
}

.detail-list--compact .detail-item {
  grid-template-columns: minmax(110px, 140px) minmax(0, 1fr);
  align-items: start;
  column-gap: 1rem;
  row-gap: 0;
}

.detail-item dt {
  font-size: 0.875rem;
}

.detail-item dd {
  margin: 0;
  font-weight: 500;
}

.detail-list--compact .detail-item dd {
  word-break: break-word;
}

.actions-grid {
  display: grid;
  gap: 0.85rem;
}

.action-protection-list {
  display: grid;
  gap: 0.4rem;
}

.action-protection-item {
  color: var(--p-text-muted-color, var(--p-text-color-secondary));
  font-size: 0.875rem;
}

.summary-card,
.status-item {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 1rem;
  padding: 0.85rem 1rem;
  border: 1px solid var(--p-surface-200);
  border-radius: 0.9rem;
}

.summary-card {
  flex-direction: column;
  align-items: flex-start;
}

.summary-stat,
.summary-stat {
  font-size: 1.35rem;
  font-weight: 700;
}

.summary-detail,
.summary-meta {
  color: var(--p-text-muted-color, var(--p-text-color-secondary));
}

.summary-link {
  padding: 0;
  font-size: 1.1rem;
  font-weight: 600;
}

.summary-card--compact {
  gap: 0.45rem;
  padding: 0.9rem 1rem;
}

.summary-stat-row {
  display: flex;
  align-items: baseline;
  gap: 0.45rem;
}

.summary-stat-label {
  color: var(--p-text-muted-color, var(--p-text-color-secondary));
  font-size: 0.95rem;
  font-weight: 600;
}

.detail-card--interactive {
  cursor: pointer;
  transition: border-color 0.2s ease, transform 0.2s ease, box-shadow 0.2s ease;
}

.detail-card--interactive:hover {
  transform: translateY(-1px);
}

.detail-card--interactive:deep(.p-card) {
  height: 100%;
}

.detail-card--interactive:deep(.p-card-body) {
  height: 100%;
}

.detail-card--interactive:hover:deep(.p-card) {
  border-color: var(--primary-color);
  box-shadow: 0 10px 24px color-mix(in srgb, var(--primary-color) 10%, transparent);
}

@media (max-width: 768px) {
  .detail-list--compact .detail-item,
  .status-item {
    align-items: flex-start;
    flex-direction: column;
  }
}
</style>
