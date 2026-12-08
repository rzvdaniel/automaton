import { nextTick, ref, watch, type Ref } from 'vue'

const SIX_DIGITS = /^\d{6}$/

export function useCodeBox(code: Ref<string>, autoSubmit: () => boolean, submit: () => Promise<unknown> | unknown) {
  const box = ref<{ $el: HTMLInputElement } | null>(null)
  const setBox = (component: unknown) => { box.value = component as { $el: HTMLInputElement } | null }
  let lastSent = ''

  async function focus(select = false) {
    await nextTick()
    const el = box.value?.$el
    if (!el) return
    el.focus({ preventScroll: true })
    if (select) el.select()
  }

  watch(code, (value) => {
    const digits = value.replace(/\s/g, '')
    if (!SIX_DIGITS.test(digits)) {
      lastSent = ''
      return
    }
    if (!autoSubmit() || digits === lastSent) return
    lastSent = digits
    void submit()
  })

  return { setBox, focus }
}
