export type SettingsTabKey = 'account' | 'appearance' | 'connect' | 'keys' | 'secrets' | 'email' | 'company'

export interface SettingsTab { key: SettingsTabKey; label: string; badge?: string }

/** The tabs this person sees. Email is for system administrators, with a badge while email is not set up. */
export function settingsTabs(isSystemAdministrator: boolean, emailMissing: boolean, companySignIn = false): SettingsTab[] {
  const tabs: SettingsTab[] = [
    { key: 'account', label: 'Account' },
    { key: 'appearance', label: 'Appearance' },
    { key: 'connect', label: 'Connect your AI' },
    { key: 'keys', label: 'API keys' },
    { key: 'secrets', label: 'Personal secrets' },
  ]
  if (isSystemAdministrator) tabs.push({ key: 'email', label: 'Email', badge: emailMissing ? '!' : undefined })
  if (isSystemAdministrator && companySignIn) tabs.push({ key: 'company', label: 'Company sign-in' })
  return tabs
}

/** Older links (#agents, #server) still open the tab that now holds their content. */
const aliases: Record<string, SettingsTabKey> = {
  account: 'account', appearance: 'appearance', connect: 'connect', keys: 'keys', secrets: 'secrets', email: 'email', company: 'company', agents: 'connect', server: 'email',
}

/** The tab a URL hash opens; an unknown hash, or Email for a non-administrator, opens Account. */
export function resolveSettingsTab(hash: string, isSystemAdministrator: boolean, companySignIn = false): SettingsTabKey {
  const key = aliases[hash.replace(/^#/, '')]
  const hidden = (key === 'email' && !isSystemAdministrator) || (key === 'company' && !(isSystemAdministrator && companySignIn))
  return !key || hidden ? 'account' : key
}
