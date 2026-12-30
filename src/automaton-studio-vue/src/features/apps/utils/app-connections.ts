import type { AppConnection, AppConnections, ConnectionParty } from '../services/app-connections.service'

/** Something waits: an app to choose, or a part nobody decided on. */
export const isWaiting = (item: AppConnection) => item.status === 'choose-app' || item.waiting.length > 0

export const asksForMore = (item: AppConnection) => item.waiting.length > 0 && item.allowed.length > 0

/** How many connections wait for this person on this app's page; the count beside the tab. */
export const waitingForMe = (state: AppConnections) =>
  state.canUse.filter((item) => item.status === 'choose-app' && item.choices.length > 0).length
  + state.usedBy.filter((item) => item.waiting.length > 0 && item.canApprove).length

/** Said about the asking app, which is often someone else's. */
export function audienceOf(app: ConnectionParty): string {
  switch (app.audience) {
    case 'internet': return 'Anyone on the internet'
    case 'server': return 'Everyone on this server'
    case 'team': return 'Its team'
    case 'people': return 'People its owner chose'
    default: return 'Only its owner'
  }
}

export interface ConnectionPill { label: string; tone: 'ok' | 'warn' | 'quiet' }

export function connectionPill(item: AppConnection): ConnectionPill {
  switch (item.status) {
    case 'choose-app': return item.choices.length > 0 ? { label: 'Choose the app', tone: 'warn' } : { label: 'Not installed', tone: 'warn' }
    case 'offer-missing': return { label: 'No longer offered', tone: 'warn' }
    case 'rejected': return { label: 'Rejected', tone: 'quiet' }
    case 'waiting': return { label: 'Waiting', tone: 'warn' }
    default: return item.provider?.available === false ? { label: 'Unavailable', tone: 'warn' }
      : asksForMore(item) ? { label: 'Asks for more', tone: 'warn' } : { label: 'Connected', tone: 'ok' }
  }
}
