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
    ],
  })
  return mount(AppCard, {
    global: { plugins: [router] },
    props: {
      kind: 'catalog',
      name: 'Demo App',
      authorLine: 'by Automaton',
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
  it('keeps the full summary in one clamped block above the footer', () => {
    const wrapper = mountCard()
    const summary = wrapper.find('.app-card-summary')
    expect(summary.text()).toBe(LONG_SUMMARY.trim())

    // The footer stays below the text block however long the summary is,
    // so flexbox pins it to the card's bottom line across the row.
    const body = wrapper.find('.app-card-body').element
    const order = [...body.children].map((child) => child.className)
    expect(order).toEqual(['app-card-top', 'app-card-main', 'app-card-foot'])
    expect(wrapper.findComponent(RouterLink).props('to')).toBe('/catalog/demo')
  })

  it('shows a two-letter mark on the wash without an icon, and a category cover without a screenshot', () => {
    const wrapper = mountCard()
    expect(wrapper.find('.app-card-icon.mark').text()).toBe('DA')
    const cover = wrapper.find('.app-card-cover.bare')
    expect(cover.exists()).toBe(true)
    // #e5ece6, #c9d9cd serialized as rgb() by the DOM.
    expect(cover.attributes('style')).toContain('linear-gradient(135deg, rgb(229, 236, 230), rgb(201, 217, 205))')
  })

  it('links a live card to its details and its running app', () => {
    const wrapper = mountCard({
      kind: 'live',
      authorLine: 'by Razvan Predescu · games',
      detailTo: '/live/harbour',
      openUrl: 'https://harbour.apps.automaton.monster/',
    })
    expect(wrapper.find('.app-card-live').text()).toBe('live')
    const details = wrapper.find('.app-card-details')
    expect(details.text()).toBe('Details')
    const open = wrapper.find('.app-card-foot a[target="_blank"]')
    expect(open.attributes('href')).toBe('https://harbour.apps.automaton.monster/')
  })
})
