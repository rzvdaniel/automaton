// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'

const listFiles = vi.fn()
const viewFile = vi.fn()
const downloadFile = vi.fn()
vi.mock('../services/apps.service', () => ({
  appsService: {
    listFiles: (...a: unknown[]) => listFiles(...a),
    viewFile: (...a: unknown[]) => viewFile(...a),
    downloadFile: (...a: unknown[]) => downloadFile(...a),
  },
}))

import AppFilesTab from './AppFilesTab.vue'

const root = {
  volume: 'data', volumes: ['data'], path: '', totalBytes: 43 * 1024 * 1024,
  entries: [
    { name: 'ghost.db', kind: 'file', size: 1_100_000, modified: '2026-12-06T10:00:00Z' },
    { name: 'config.json', kind: 'file', size: 2048, modified: '2026-11-12T10:00:00Z' },
    { name: 'images', kind: 'folder', size: null, modified: '2026-12-06T09:00:00Z' },
  ],
}
const images = { ...root, path: 'images', totalBytes: null, entries: [{ name: 'a.png', kind: 'file', size: 10, modified: null }] }

describe('AppFilesTab', () => {
  beforeEach(() => vi.clearAllMocks())

  it('lists the volume total and the folders first', async () => {
    listFiles.mockResolvedValue(root)
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    expect(wrapper.get('[data-testid=files-total]').text()).toContain('43.0 MB')
    expect(wrapper.findAll('[data-testid=file-row]').map((row) => row.find('.name').text())).toEqual(['images/', 'config.json', 'ghost.db'])
  })

  it('opens a folder, then goes back through the breadcrumb', async () => {
    listFiles.mockResolvedValueOnce(root).mockResolvedValueOnce(images).mockResolvedValueOnce(root)
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    await wrapper.get('[data-testid=open-folder]').trigger('click')
    await flushPromises()
    expect(listFiles).toHaveBeenLastCalledWith('a1', 'images')
    expect(wrapper.get('[data-testid=crumb]').text()).toBe('images')
    expect(wrapper.get('[data-testid=files-total]').text()).toContain('43.0 MB')
    await wrapper.get('[data-testid=crumb-root]').trigger('click')
    await flushPromises()
    expect(listFiles).toHaveBeenLastCalledWith('a1', '')
    expect(wrapper.findAll('[data-testid=crumb]')).toHaveLength(0)
  })

  it('shows a text file as plain text, never as HTML', async () => {
    listFiles.mockResolvedValue(root)
    viewFile.mockResolvedValue('<b>bold</b>')
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    const row = wrapper.findAll('[data-testid=file-row]')[1]!
    await row.get('[data-testid=view]').trigger('click')
    await flushPromises()
    expect(viewFile).toHaveBeenCalledWith('a1', 'config.json')
    expect(wrapper.get('[data-testid=file-text]').text()).toBe('<b>bold</b>')
    expect(wrapper.find('[data-testid=file-text] b').exists()).toBe(false)
  })

  it('offers View only up to 1 MB and Download for every file', async () => {
    listFiles.mockResolvedValue({ ...root, entries: [{ name: 'big.log', kind: 'file', size: 2 * 1024 * 1024, modified: null }] })
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    expect(wrapper.find('[data-testid=view]').exists()).toBe(false)
    expect(wrapper.find('[data-testid=download]').exists()).toBe(true)
  })

  it('downloads a file through the API', async () => {
    listFiles.mockResolvedValue(root)
    downloadFile.mockResolvedValue(new Blob(['x']))
    const create = vi.fn().mockReturnValue('blob:x')
    Object.assign(URL, { createObjectURL: create, revokeObjectURL: vi.fn() })
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {})
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    await wrapper.findAll('[data-testid=file-row]')[2]!.get('[data-testid=download]').trigger('click')
    await flushPromises()
    expect(downloadFile).toHaveBeenCalledWith('a1', 'ghost.db')
    expect(click).toHaveBeenCalled()
  })

  it('says so when the folder is not there', async () => {
    listFiles.mockRejectedValue({ response: { status: 404 } })
    const wrapper = mount(AppFilesTab, { props: { appId: 'a1' } })
    await flushPromises()
    expect(wrapper.get('[data-testid=files-error]').text()).toContain('not there')
  })
})
