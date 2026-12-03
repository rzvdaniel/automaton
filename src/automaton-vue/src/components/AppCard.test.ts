// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter, RouterLink } from 'vue-router'
import AppCard from './AppCard.vue'

const LONG_SUMMARY =
  'A very long summary that goes on and on about everything the app does, far beyond two lines, ' +
  'so the card must clamp it with CSS while keeping every card in the row the same height. '.repeat(4)

function mountCard(props: Record<string, unknown> = {}) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', component: { template: '<div />' } },
      { path: '/catalog/demo', component: { template: '<div />' } },
      { path: '/live/harbour', component: { template: '<div />' } },
    ],
  })
  return mount(AppCard, {
    global: { plugins: [router] },
    props: {
      kind: 'catalog',
      name: 'Demo App',
      author: 'Automaton',
      summary: LONG_SUMMARY,
      iconUrl: null,
      coverUrl: null,
      category: 'Monitoring',
      detailTo: '/catalog/demo',
      licence: 'Apache 2.0',
      ...props,
    },
  })
}

describe('AppCard', () => {
  it('is one link to the app page, with no buttons inside', () => {
    const wrapper = mountCard()
    const root = wrapper.findComponent(RouterLink)
    expect(root.exists()).toBe(true)
    expect(root.props('to')).toBe('/catalog/demo')
    expect(wrapper.findAll('button')).toHaveLength(0)
    expect(wrapper.findAll('a')).toHaveLength(1)
  })

  it('keeps the full summary in one clamped block above the footer', () => {
    const wrapper = mountCard()
    const summary = wrapper.find('.app-card-summary')
    expect(summary.text()).toBe(LONG_SUMMARY.trim())

    // The byline stays below the summary however long it is,
    // so flexbox pins it to the card's bottom line across the row.
    const body = wrapper.find('.app-card-body').element
    const order = [...body.children].map((child) => child.className)
    expect(order).toEqual(['app-card-top', 'app-card-summary', 'app-card-by'])
    expect(wrapper.find('.app-card-by').text()).toBe('by Automaton · Apache 2.0')
  })

  it('omits the licence text when no licence is stated', () => {
    const wrapper = mountCard({ licence: '' })
    expect(wrapper.find('.app-card-by').text()).toBe('by Automaton')
    expect(wrapper.text()).not.toContain('Licence not stated')
  })

  it('shows a two-letter mark on the wash without an icon, and a category cover without a screenshot', () => {
    const wrapper = mountCard()
    expect(wrapper.find('.app-card-icon.mark').text()).toBe('DA')
    const cover = wrapper.find('.app-card-cover.bare')
    expect(cover.exists()).toBe(true)
    // #e5ece6, #c9d9cd serialized as rgb() by the DOM.
    expect(cover.attributes('style')).toContain('linear-gradient(135deg, rgb(229, 236, 230), rgb(201, 217, 205))')
  })

  it('renders a live card with the Open pill and Creator · Category', () => {
    const wrapper = mountCard({
      kind: 'live',
      name: 'Harbour',
      author: 'Razvan Predescu',
      category: 'Games',
      detailTo: '/live/harbour',
      openUrl: 'https://harbour.apps.automaton.monster/',
    })
    expect(wrapper.findComponent(RouterLink).props('to')).toBe('/live/harbour')
    expect(wrapper.find('.app-card-live-name').text()).toBe('Harbour')
    expect(wrapper.find('.app-card-open').text()).toBe('Open to use')
    expect(wrapper.find('.app-card-live-meta').text()).toBe('Razvan Predescu · Games')
  })

  it('hides the Open pill when the live app has no launch URL, and never renders an empty link', () => {
    const wrapper = mountCard({
      kind: 'live',
      detailTo: '/live/harbour',
      openUrl: '',
    })
    expect(wrapper.find('.app-card-open').exists()).toBe(false)
    expect(wrapper.findAll('a')).toHaveLength(1)
    expect(wrapper.find('a').attributes('href')).not.toBe('')
  })
})
