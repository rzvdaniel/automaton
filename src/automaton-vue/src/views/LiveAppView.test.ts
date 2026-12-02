// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import LiveAppView from './LiveAppView.vue'

// Same rule as the catalog page: a description full of markdown and HTML must
// show as plain text, exactly as stored, and never turn into markup (#2041).
const MARKDOWN_DESCRIPTION = [
  '# Demo App',
  '',
  'Run `demo --all` and read [the manual](https://example.test/manual) first.',
  '',
  '<script>alert("xss")</scr' + 'ipt>',
].join('\n')

const MARKETPLACE_JSON = [
  {
    id: '11111111-2222-3333-4444-555555555555',
    name: 'Demo App',
    creatorDisplayName: 'Automaton',
    summary: 'Does the demo thing. See [the manual](https://example.test/manual) for `flags`.',
    description: MARKDOWN_DESCRIPTION,
    category: 'Games',
    tags: 'demo, test',
    publicUrl: 'demo',
    publishedAt: '2026-11-14T00:00:00Z',
    updatedAt: '2026-11-26T00:00:00Z',
  },
]

async function mountLivePage() {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/live/:id', component: LiveAppView }],
  })
  router.push('/live/demo')
  await router.isReady()
  const fetchMock = vi.fn(async (input: RequestInfo | URL): Promise<Response> => {
    void input
    return new Response(JSON.stringify(MARKETPLACE_JSON), { status: 200 })
  })
  vi.stubGlobal('fetch', fetchMock)
  const wrapper = mount(LiveAppView, { global: { plugins: [router] } })
  await flushPromises()
  await flushPromises()
  return { wrapper, fetchMock }
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('LiveAppView', () => {
  it('shows summary and description as plain text, never as rendered markdown', async () => {
    const { wrapper } = await mountLivePage()
    expect(wrapper.find('.app-title-text h1').text()).toBe('Demo App')

    const summary = wrapper.find('.app-title-text .lede')
    expect(summary.text()).toBe(MARKETPLACE_JSON[0]!.summary)
    expect(summary.find('a').exists()).toBe(false)

    const about = wrapper.find('.about')
    expect(about.exists()).toBe(true)
    expect(about.text()).toContain('# Demo App')
    expect(about.text()).toContain('[the manual](https://example.test/manual)')
    expect(about.text()).toContain('alert("xss")')
    expect(about.find('h1').exists()).toBe(false)
    expect(about.find('a').exists()).toBe(false)
    expect(about.find('code').exists()).toBe(false)
    expect(about.find('script').exists()).toBe(false)
  })

  it('never fetches an app README or docs page', async () => {
    const { fetchMock } = await mountLivePage()
    const urls = fetchMock.mock.calls.map((call) => String(call[0]).toLowerCase())
    expect(urls.length).toBeGreaterThan(0)
    expect(urls.some((url) => url.includes('readme') || url.includes('/docs'))).toBe(false)
  })
})
