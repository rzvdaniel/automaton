import { describe, expect, it } from 'vitest'
import {
  appTabs,
  DEFAULT_APP_VIEW,
  resolveAppView,
  withoutAuthoringQuery,
} from './app-navigation'

describe('app page navigation', () => {
  it('opens on Overview; a read-only person sees Overview and Activity', () => {
    expect(DEFAULT_APP_VIEW).toBe('overview')
    expect(appTabs().map((tab) => tab.label)).toEqual(['Overview', 'Activity'])
  })

  it('shows each tab only where it applies', () => {
    const labels = (options: Parameters<typeof appTabs>[0]) => appTabs(options).map((tab) => tab.label)
    expect(labels({ canManage: true, isPublishable: true, hasSecrets: true, hasActions: true, isAdmin: true, canOpenFiles: true }))
      .toEqual(['Overview', 'Activity', 'Actions', 'Settings', 'Secrets', 'Domain', 'Source', 'Docs', 'Store listing', 'Admin'])
    expect(labels({ canManage: true, isPublishable: true })).toEqual(['Overview', 'Activity', 'Settings', 'Domain', 'Source', 'Docs', 'Store listing'])
    expect(labels({ canManage: true })).toEqual(['Overview', 'Activity', 'Settings', 'Source', 'Docs'])
    expect(labels({ isAdmin: true })).toEqual(['Overview', 'Activity', 'Admin'])
    expect(labels({ canRestore: true, canManage: true })).toEqual(['Overview', 'Activity', 'Backups', 'Settings', 'Source', 'Docs'])
    expect(labels({ canViewData: true, canManage: true })).toEqual(['Overview', 'Activity', 'Files', 'Settings', 'Source', 'Docs'])
    expect(labels({ canManage: true, hasSecrets: true, canSeeConnections: true })).toEqual(['Overview', 'Activity', 'Settings', 'Secrets', 'Connections', 'Source', 'Docs'])
    expect(labels({ isAdmin: true, canOpenFiles: true })).toEqual(['Overview', 'Activity', 'Source', 'Docs', 'Admin'])
  })

  it('badges the Admin tab with the waiting permission requests, only when there are some', () => {
    const admin = (waitingPermissions: number) => appTabs({ isAdmin: true, waitingPermissions }).find((tab) => tab.key === 'admin')
    expect(admin(2)?.badge).toBe(2)
    expect(admin(0)?.badge).toBeUndefined()
    expect(appTabs({ canManage: true, waitingPermissions: 1 }).some((tab) => tab.badge)).toBe(false)
  })

  it('badges the Connections tab with what this person can act on', () => {
    const tab = (waitingConnections: number) => appTabs({ canSeeConnections: true, waitingConnections }).find((item) => item.key === 'connections')
    expect(tab(2)?.badge).toBe(2)
    expect(tab(0)?.badge).toBeUndefined()
  })

  it('keeps every earlier ?view= link working', () => {
    for (const view of ['logs', 'deployments']) expect(resolveAppView(view)).toBe('activity')
    for (const view of ['runtime', 'targets', 'contract']) expect(resolveAppView(view)).toBe('overview')
    expect(resolveAppView('more')).toBe('settings')
    for (const view of ['actions', 'docs', 'source', 'secrets', 'domain', 'store', 'backups', 'files', 'settings', 'admin']) expect(resolveAppView(view)).toBe(view)
  })

  it('falls back to Overview for removed authoring views and unknown values', () => {
    expect(resolveAppView('build')).toBe('overview')
    expect(resolveAppView('snapshots')).toBe('overview')
    expect(resolveAppView('publishing')).toBe('overview')
    expect(resolveAppView('unknown')).toBe('overview')
    expect(resolveAppView(undefined)).toBe('overview')
  })

  it('removes prompt and authoring-view deep links without dropping operational context', () => {
    expect(withoutAuthoringQuery({
      prompt: 'build an app',
      mode: 'agent',
      model: 'legacy',
      tab: 'files',
      view: 'build',
      target: 'live',
    })).toEqual({ target: 'live' })
  })

  it('removes legacy Source snapshots deep links without dropping the selected target', () => {
    expect(withoutAuthoringQuery({ view: 'snapshots', target: 'staging' })).toEqual({
      target: 'staging',
    })
  })
})
