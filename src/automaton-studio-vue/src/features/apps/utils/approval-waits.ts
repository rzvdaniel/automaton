import { wantsText } from '@/features/admin/utils/permissionRequests'

/** What waits for an administrator on one app: permissions not yet approved and machines whose host access was suspended. */
export interface ApprovalWaits {
  permissions: string[]
  suspendedMachines: string[]
}

export const noWaits: ApprovalWaits = { permissions: [], suspendedMachines: [] }

/** Permissions to name; host access is named through its machines when some are suspended. */
export function waitingPermissionsToName(waits: ApprovalWaits): string[] {
  return waits.permissions.filter((item) => item !== 'runner:host-exec' || waits.suspendedMachines.length === 0)
}

export function approvalWaitCount(waits: ApprovalWaits): number {
  return waitingPermissionsToName(waits).length + waits.suspendedMachines.length
}

/** The short meaning shown in brackets after a permission, for example "read server status". */
export const shortMeaning = wantsText
