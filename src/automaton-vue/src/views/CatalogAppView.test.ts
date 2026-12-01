// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import CatalogAppView from './CatalogAppView.vue'

// A description full of markdown and HTML: the app page must show it as plain
// text, exactly as stored, and never turn it into markup (#2041).
const MARKDOWN_DESCRIPTION = [
  '# Demo App',
  '',
  'Run `demo --all` and read [the manual](https://example.test/manual) first.',
  '',
  '<script>alert("xss")</scr' + 'ipt>',
  '',
  '| A | B |',
  '|---|---|',
  '| 1 | 2 |',
].join('\n')

const CATALOG_JSON = {
  repo: 'rzvdaniel/automaton-apps',
  apps: [
    {
      id: 'demo',
      name: 'Demo App',
      summary: 'Does the demo thing. See [the manual](https://example.test/manual) for `flags`.',
      category: 'Monitoring',
      folder: 'maintenance/demo',
      commit: '2da8f764a145673b53f51535eda8a1103494061c',
      minServerVersion: '0.2.1',
      permissions: ['server:read'],
      publisher: { name: 'Automaton' },
    },
  ],
}

function stubFetch() {
  return vi.fn(async (input: RequestInfo | URL): Promise<Response> => {
    const url = String(input)
    if (url.endsWith('catalog.json')) return new Response(JSON.stringify(CATALOG_JSON), { status: 200 })
    if (url.endsWith('automaton.json')) {
      return new Response(JSON.stringify({ description: MARKDOWN_DESCRIPTION }), { status: 200 })
    }
    return new Response(JSON.stringify([]), { status: 200 })
  })
}

async function mountAppPage() {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/catalog/:id', component: CatalogAppView }],
  })
  router.push('/catalog/demo')
  await router.isReady()
  const fetchMock = stubFetch()
  vi.stubGlobal('fetch', fetchMock)
  const wrapper = mount(CatalogAppView, { global: { plugins: [router] } })
  await flushPromises()
  await flushPromises()
  return { wrapper, fetchMock }
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('CatalogAppView', () => {
  it('shows summary and description as plain text, never as rendered markdown', async () => {
    const { wrapper } = await mountAppPage()
    expect(wrapper.find('.app-title-text h1').text()).toBe('Demo App')

    const summary = wrapper.find('.app-title-text .lede')
    expect(summary.text()).toBe(CATALOG_JSON.apps[0]!.summary)
    expect(summary.find('a').exists()).toBe(false)

    const about = wrapper.find('.about')
    expect(about.exists()).toBe(true)
    expect(about.text()).toContain('# Demo App')
    expect(about.text()).toContain('[the manual](https://example.test/manual)')
    expect(about.text()).toContain('alert("xss")')
    expect(about.find('h1').exists()).toBe(false)
    expect(about.find('a').exists()).toBe(false)
    expect(about.find('code').exists()).toBe(false)
    expect(about.find('table').exists()).toBe(false)
    expect(about.find('script').exists()).toBe(false)
  })

  it('never fetches an app README or docs page', async () => {
    const { fetchMock } = await mountAppPage()
    const urls = fetchMock.mock.calls.map((call) => String(call[0]).toLowerCase())
    expect(urls.length).toBeGreaterThan(0)
    expect(urls.some((url) => url.includes('readme') || url.includes('/docs'))).toBe(false)
  })
})
