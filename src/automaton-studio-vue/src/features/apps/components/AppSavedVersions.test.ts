// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const listSavedVersions = vi.fn()
const restoreSavedVersion = vi.fn()
vi.mock('../services/apps.service', () => ({ appsService: { listSavedVersions: (...a: unknown[]) => listSavedVersions(...a), restoreSavedVersion: (...a: unknown[]) => restoreSavedVersion(...a) } }))

import PrimeVue from 'primevue/config'
import ToastService from 'primevue/toastservice'
import AppSavedVersions from './AppSavedVersions.vue'

const saved = { id: 'v1', versionNumber: 3, summary: 'Your edits before updating to 2da8f76', createdAt: '2026-11-30T10:00:00Z', restorable: true }
const mountIt = (canUpdate = true) => mount(AppSavedVersions, { props: { appId: 'a1', canUpdate }, global: { plugins: [PrimeVue, ToastService] } })

describe('AppSavedVersions', () => {
  beforeEach(() => vi.clearAllMocks())

  it('lists the saved versions and restores the chosen one', async () => {
    listSavedVersions.mockResolvedValue([saved])
    restoreSavedVersion.mockResolvedValue({})
    const wrapper = mountIt()
    await flushPromises()
    expect(wrapper.text()).toContain('Your edits before updating to 2da8f76')
    await wrapper.find('[data-testid="saved-version-restore"]').trigger('click')
    await flushPromises()
    expect(restoreSavedVersion).toHaveBeenCalledWith('a1', 3)
    expect(wrapper.emitted('work-ended')?.[0]).toEqual([true])
  })

  it('shows nothing without versions, and no Restore for people who cannot update or pruned versions', async () => {
    listSavedVersions.mockResolvedValue([])
    expect(mountIt().find('[data-testid="saved-versions"]').exists()).toBe(false)
    listSavedVersions.mockResolvedValue([saved, { ...saved, id: 'v2', versionNumber: 2, restorable: false }])
    const viewer = mountIt(false)
    await flushPromises()
    expect(viewer.find('[data-testid="saved-version-restore"]').exists()).toBe(false)
    const owner = mountIt()
    await flushPromises()
    expect(owner.findAll('[data-testid="saved-version-restore"]')).toHaveLength(1)
  })
})
