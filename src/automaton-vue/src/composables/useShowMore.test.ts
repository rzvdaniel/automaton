// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { computed, defineComponent } from 'vue'
import { flushPromises, mount } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import { parseShown, useShowMore } from './useShowMore'

const ITEMS = Array.from({ length: 30 }, (_, i) => `app-${i}`)

const Harness = defineComponent({
  template: `
    <div>
      <span data-testid="count">{{ visible.length }}</span>
      <span data-testid="more">{{ hasMore ? 'yes' : 'no' }}</span>
      <button data-testid="show" @click="showMore">Show more</button>
      <button data-testid="reset" @click="reset">Reset</button>
    </div>`,
  setup() {
    const filtered = computed(() => ITEMS)
    return useShowMore(filtered)
  },
})

async function mountHarness(path: string) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/', component: Harness }],
  })
  router.push(path)
  await router.isReady()
  const wrapper = mount(Harness, { global: { plugins: [router] } })
  return { wrapper, router }
}

describe('useShowMore', () => {
  it('parses the show query, defaulting to 24', () => {
    expect(parseShown(undefined)).toBe(24)
    expect(parseShown('48')).toBe(48)
    expect(parseShown('abc')).toBe(24)
    expect(parseShown('3')).toBe(24)
  })

  it('shows 24 first and adds 24 per click, keeping ?show in the address', async () => {
    const { wrapper, router } = await mountHarness('/')
    expect(wrapper.find('[data-testid="count"]').text()).toBe('24')
    expect(wrapper.find('[data-testid="more"]').text()).toBe('yes')
    await wrapper.find('[data-testid="show"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="count"]').text()).toBe('30')
    expect(wrapper.find('[data-testid="more"]').text()).toBe('no')
    expect(router.currentRoute.value.query.show).toBe('48')
  })

  it('restores the place from ?show and drops it on reset', async () => {
    const { wrapper, router } = await mountHarness('/?show=48')
    expect(wrapper.find('[data-testid="count"]').text()).toBe('30')
    await wrapper.find('[data-testid="reset"]').trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="count"]').text()).toBe('24')
    expect(router.currentRoute.value.query.show).toBeUndefined()
  })
})
