// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import AppListToolbar from './AppListToolbar.vue'
import type { CategoryCount } from '@/composables/appDisplay'

const MANY: CategoryCount[] = [
  { name: 'Games', count: 9 },
  { name: 'Monitoring', count: 7 },
  { name: 'Maintenance', count: 5 },
  { name: 'Publishing', count: 4 },
  { name: 'Education', count: 2 },
  { name: 'Space', count: 1 },
]

function mountToolbar(props: Record<string, unknown> = {}) {
  return mount(AppListToolbar, {
    props: {
      search: '',
      category: 'All',
      counts: MANY,
      searchLabel: 'Search apps',
      ...props,
    },
  })
}

describe('AppListToolbar', () => {
  it('shows All plus the 4 biggest categories as pills, the rest behind More', () => {
    const wrapper = mountToolbar()
    const pills = wrapper.findAll('.apps-pills > .pill').map((pill) => pill.text())
    expect(pills).toEqual(['All', 'Games', 'Monitoring', 'Maintenance', 'Publishing'])
    expect(wrapper.find('.more-btn').exists()).toBe(true)
    expect(wrapper.find('.more-menu').exists()).toBe(false)
  })

  it('emits the search text and the picked category', async () => {
    const wrapper = mountToolbar()
    await wrapper.find('.apps-search input').setValue('backup')
    expect(wrapper.emitted('update:search')).toEqual([['backup']])
    await wrapper.findAll('.apps-pills > .pill')[2]!.trigger('click')
    expect(wrapper.emitted('update:category')).toEqual([['Monitoring']])
  })

  it('opens More and shows a picked rest category as a selected pill', async () => {
    const wrapper = mountToolbar()
    await wrapper.find('.more-btn').trigger('click')
    const options = wrapper.findAll('.more-menu button')
    expect(options.map((option) => option.text())).toEqual(['Education', 'Space'])
    await options[0]!.trigger('click')
    expect(wrapper.emitted('update:category')).toEqual([['Education']])
    expect(wrapper.find('.more-menu').exists()).toBe(false)

    await wrapper.setProps({ category: 'Education' })
    const selected = wrapper.findAll('.apps-pills > .pill[aria-pressed="true"]')
    expect(selected.map((pill) => pill.text())).toEqual(['Education'])
  })

  it('shows every category as a pill and no More button when there are few', () => {
    const wrapper = mountToolbar({
      counts: [
        { name: 'Games', count: 2 },
        { name: 'Space', count: 1 },
      ],
    })
    expect(wrapper.findAll('.apps-pills > .pill').map((pill) => pill.text())).toEqual([
      'All',
      'Games',
      'Space',
    ])
    expect(wrapper.find('.more-btn').exists()).toBe(false)
  })
})
