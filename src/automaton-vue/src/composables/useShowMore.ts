import { computed, ref } from 'vue'
import type { ComputedRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'

// Paging for the Catalog and Live lists (#2041): the first 24 apps show, then
// "Show more" adds 24 at a time and the address keeps it (?show=48) so the
// back button and shared links keep the place. Filters apply first: the page
// calls reset() whenever the search or category changes.
export const APP_PAGE_SIZE = 24

export function parseShown(value: unknown): number {
  const n = typeof value === 'string' ? Number.parseInt(value, 10) : Number.NaN
  if (!Number.isFinite(n) || n < APP_PAGE_SIZE) return APP_PAGE_SIZE
  return Math.floor(n)
}

export function useShowMore<T>(filtered: ComputedRef<readonly T[]>) {
  const route = useRoute()
  const router = useRouter()
  const shown = ref(parseShown(route.query.show))

  const visible = computed(() => filtered.value.slice(0, shown.value))
  const hasMore = computed(() => filtered.value.length > shown.value)

  function writeQuery(n: number) {
    const query = { ...route.query }
    if (n > APP_PAGE_SIZE) query.show = String(n)
    else delete query.show
    void router.replace({ query })
  }

  function showMore() {
    shown.value += APP_PAGE_SIZE
    writeQuery(shown.value)
  }

  function reset() {
    if (shown.value === APP_PAGE_SIZE && route.query.show === undefined) return
    shown.value = APP_PAGE_SIZE
    writeQuery(APP_PAGE_SIZE)
  }

  return { shown, visible, hasMore, showMore, reset }
}
