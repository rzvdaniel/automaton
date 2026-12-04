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
const mountIt = (canUpdate = true) => mount(AppSavedVersions, { props: { appId: 'a1', canUpdate }, attachTo: document.body, global: { plugins: [PrimeVue, ToastService] } })

describe('AppSavedVersions', () => {
  beforeEach(() => { vi.clearAllMocks(); document.body.innerHTML = '' })

  it('lists the saved versions and restores the chosen one', async () => {
    listSavedVersions.mockResolvedValue([saved])
    restoreSavedVersion.mockResolvedValue({})
    const wrapper = mountIt()
    await flushPromises()
    expect(wrapper.get('[data-testid="saved-versions-open"]').text()).toContain('Saved versions (1)')
    await wrapper.get('[data-testid="saved-versions-open"]').trigger('click')
    await flushPromises()
    expect(document.body.textContent).toContain('Your edits before updating to 2da8f76')
    ;(document.querySelector('[data-testid="saved-version-restore"]') as HTMLElement).click()
    await flushPromises()
    expect(restoreSavedVersion).toHaveBeenCalledWith('a1', 3)
    expect(wrapper.emitted('work-ended')?.[0]).toEqual([true])
  })

  it('shows nothing without versions, and no Restore for people who cannot update or pruned versions', async () => {
    listSavedVersions.mockResolvedValue([])
    const none = mountIt()
    await flushPromises()
    expect(none.find('[data-testid="saved-versions-open"]').exists()).toBe(false)
    listSavedVersions.mockResolvedValue([saved, { ...saved, id: 'v2', versionNumber: 2, restorable: false }])
    const viewer = mountIt(false)
    await flushPromises()
    await viewer.get('[data-testid="saved-versions-open"]').trigger('click')
    await flushPromises()
    expect(document.querySelector('[data-testid="saved-version-restore"]')).toBeNull()
    viewer.unmount()
    const owner = mountIt()
    await flushPromises()
    await owner.get('[data-testid="saved-versions-open"]').trigger('click')
    await flushPromises()
    expect(document.querySelectorAll('[data-testid="saved-version-restore"]')).toHaveLength(1)
  })
})
