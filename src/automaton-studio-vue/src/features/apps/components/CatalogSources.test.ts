// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const getCatalogSources = vi.fn()
const addCatalogSource = vi.fn()
const setCatalogSourceEnabled = vi.fn()
const removeCatalogSource = vi.fn()
vi.mock('../services/apps.service', () => ({
  appsService: {
    getCatalogSources: () => getCatalogSources(),
    addCatalogSource: (...a: unknown[]) => addCatalogSource(...a),
    setCatalogSourceEnabled: (...a: unknown[]) => setCatalogSourceEnabled(...a),
    removeCatalogSource: (...a: unknown[]) => removeCatalogSource(...a),
  },
}))

import PrimeVue from 'primevue/config'
import CatalogSources from './CatalogSources.vue'

const official = { id: 'official', name: 'Official', repo: 'rzvdaniel/automaton-apps', branch: 'catalog', official: true, enabled: true, hasToken: false }
const custom = { id: 'abc', name: 'Acme', repo: 'acme/apps', branch: 'catalog', official: false, enabled: true, hasToken: true }
const mountSources = () => mount(CatalogSources, { global: { plugins: [PrimeVue] } })

describe('CatalogSources', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    getCatalogSources.mockResolvedValue([official, custom])
  })

  it('lists the sources, warns about trust, and never offers to remove the official one', async () => {
    const wrapper = mountSources()
    await flushPromises()
    expect(wrapper.text()).toContain('Only add sources you trust')
    expect(wrapper.text()).toContain('acme/apps')
    expect(wrapper.text()).toContain('Private')
    expect(wrapper.find('[aria-label="Remove Official"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="Remove Acme"]').exists()).toBe(true)
  })

  it('does not repeat the panel title inside the form', async () => {
    const wrapper = mountSources()
    await flushPromises()
    expect(wrapper.text()).not.toContain('Catalog sources')
  })

  it('adds a source with its token, clears the token field and tells the catalog to reload', async () => {
    addCatalogSource.mockResolvedValue(custom)
    const wrapper = mountSources()
    await flushPromises()
    await wrapper.find('#source-repo').setValue('https://github.com/acme/apps')
    await wrapper.find('input.catalog-token').setValue('github_pat_x')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(addCatalogSource).toHaveBeenCalledWith({ repo: 'https://github.com/acme/apps', branch: undefined, name: undefined, token: 'github_pat_x' })
    expect((wrapper.find('input.catalog-token').element as HTMLInputElement).value).toBe('')
    expect(wrapper.emitted('changed')).toHaveLength(1)
  })

  it('shows the server message when a source cannot be added', async () => {
    addCatalogSource.mockRejectedValue(Object.assign(new Error('x'), { isAxiosError: true, response: { data: { message: 'GitHub answered 404 for acme/apps' } } }))
    const wrapper = mountSources()
    await flushPromises()
    await wrapper.find('#source-repo').setValue('acme/apps')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toContain('GitHub answered 404 for acme/apps')
    expect(wrapper.emitted('changed')).toBeUndefined()
  })

  it('labels every field, explains each one and why Add is disabled', async () => {
    const wrapper = mountSources()
    await flushPromises()
    const text = wrapper.text()
    for (const label of ['Repository address', 'Branch (optional)', 'Name (optional)', 'Read token (private repositories only)'])
      expect(text).toContain(label)
    expect(wrapper.find('label[for="source-repo"]').exists()).toBe(true)
    expect(text).toContain('Leave empty to use the main branch.')
    expect(text).toContain('Leave empty to use the repository name.')
    expect(text).toContain('read-only Contents access')
    expect(text).toContain('How do I make my own catalog?')
    expect(wrapper.find('button[type="submit"]').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="add-hint"]').text()).toContain('Enter the repository address')
    await wrapper.find('#source-repo').setValue('acme/apps')
    expect(wrapper.find('button[type="submit"]').attributes('disabled')).toBeUndefined()
    expect(wrapper.find('[data-testid="add-hint"]').exists()).toBe(false)
  })

  it('says how many apps an added source brought', async () => {
    addCatalogSource.mockResolvedValue({ ...custom, appCount: 3 })
    const wrapper = mountSources()
    await flushPromises()
    await wrapper.find('#source-repo').setValue('acme/apps')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toContain('Added Acme: 3 apps found in its catalog.')
  })

  it('removes a custom source', async () => {
    removeCatalogSource.mockResolvedValue(undefined)
    const wrapper = mountSources()
    await flushPromises()
    await wrapper.find('[aria-label="Remove Acme"]').trigger('click')
    await flushPromises()
    expect(removeCatalogSource).toHaveBeenCalledWith('abc')
    expect(wrapper.emitted('changed')).toHaveLength(1)
  })

  it('uses the shared info popup for field help', async () => {
    const wrapper = mountSources()
    await flushPromises()
    expect(wrapper.findAllComponents({ name: 'InfoButton' })).toHaveLength(4)
    await wrapper.get('[data-testid="info-button"]').trigger('click')
    await flushPromises()
    expect(document.body.textContent).toContain('catalog.json from its root')
    wrapper.unmount()
  })
})
