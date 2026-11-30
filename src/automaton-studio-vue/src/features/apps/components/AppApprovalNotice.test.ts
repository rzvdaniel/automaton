// @vitest-environment jsdom
import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import PrimeVue from 'primevue/config'
import AppApprovalNotice from './AppApprovalNotice.vue'
import { approvalWaitCount } from '../utils/approval-waits'

const mountNotice = (waits: { permissions: string[]; suspendedMachines: string[] }, isAdministrator = true) =>
  mount(AppApprovalNotice, { props: { waits, isAdministrator }, global: { plugins: [PrimeVue] } })

describe('AppApprovalNotice', () => {
  it('shows nothing when nothing waits', () => {
    const wrapper = mountNotice({ permissions: [], suspendedMachines: [] })
    expect(wrapper.find('[data-testid="approval-notice"]').exists()).toBe(false)
  })

  it('says host access is suspended and offers Review in Admin', async () => {
    const wrapper = mountNotice({ permissions: ['runner:host-exec'], suspendedMachines: ['Automaton-Runner-01'] })
    expect(wrapper.get('[data-testid="approval-title"]').text()).toBe('Host access on Automaton-Runner-01 is suspended because the app changed.')
    expect(wrapper.text()).toContain('Actions that run on that machine stop until an administrator approves again.')
    await wrapper.get('[data-testid="approval-review"]').trigger('click')
    expect(wrapper.emitted('review')).toHaveLength(1)
  })

  it('names a pending permission with its short meaning', () => {
    const wrapper = mountNotice({ permissions: ['server:read'], suspendedMachines: [] })
    expect(wrapper.get('[data-testid="approval-title"]').text()).toBe('This app asks for server:read (read server status).')
    expect(wrapper.text()).toContain('The parts that need it stay off until an administrator approves.')
  })

  it('counts several approvals in one line', () => {
    const waits = { permissions: ['server:read', 'runner:host-exec'], suspendedMachines: ['Automaton-Runner-01'] }
    expect(approvalWaitCount(waits)).toBe(2)
    const text = mountNotice(waits).get('[data-testid="approval-title"]').text().replace(/\s+/g, ' ')
    expect(text).toBe('2 approvals wait for an administrator: host access on Automaton-Runner-01, server:read.')
  })

  it('tells an owner who is not an administrator to ask one, without a button', () => {
    const wrapper = mountNotice({ permissions: [], suspendedMachines: ['Automaton-Runner-01'] }, false)
    expect(wrapper.get('[data-testid="approval-ask"]').text()).toBe('Ask an administrator of this server.')
    expect(wrapper.find('[data-testid="approval-review"]').exists()).toBe(false)
  })
})
