import { appConnectionsService } from '../services/app-connections.service'

const MAX_NAMES = 5
const MAX_WAIT_MS = 5000

/** What deleting an app does to the apps connected to it, to add to the question; empty when there are none. */
export async function connectionWarning(appId: string): Promise<string> {
  try {
    const { usedBy } = await appConnectionsService.get(appId, MAX_WAIT_MS)
    const names = [...new Map(usedBy.filter((item) => item.allowed.length > 0).map((item) => [item.app.id, item.app.name])).values()]
    if (names.length === 0) return ''
    const shown = names.slice(0, MAX_NAMES)
    if (names.length > MAX_NAMES) shown.push(`${names.length - MAX_NAMES} more`)
    const list = shown.length === 1 ? shown[0] : `${shown.slice(0, -1).join(', ')} and ${shown[shown.length - 1]}`
    return ` ${list} ${names.length === 1 ? 'uses' : 'use'} this app and may stop working.`
  } catch {
    return ' Studio could not check whether other apps use it.'
  }
}
