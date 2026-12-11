/**
 * Install feature TypeScript types
 * Based on ASP.NET API contracts:
 * - GET /api/install/status
 * - POST /api/install
 */

/**
 * Request to install Automaton with admin account details
 */
export interface InstallCommand {
  name: string
  email: string
  password: string
}

/**
 * Response from installation status check
 */
export interface InstallationStatusResponse {
  installationComplete: boolean
  setupTokenRequired: boolean
  userSignUp: boolean
}

/**
 * Form validation errors
 */
export interface InstallFormErrors {
  name?: string
  email?: string
  password?: string
  confirmPassword?: string
}

export interface InstallationCheck {
  name: string
  status: 'verified' | 'configured' | 'unverified' | 'error'
  detail: string
}

export interface SmtpSettingsSummary {
  source: 'none' | 'file' | 'studio'
  emailHost: string
  emailPort: number
  emailUseSsl: boolean
  emailAccount: string
  fromEmail: string
  supportEmail: string
  passwordSet: boolean
  verifiedAt: string | null
}

/** GET /api/install/summary (system administrators). `emailConfigured` is absent on servers older than this field. */
export interface InstallationSummary {
  version: string | null
  users: number
  apps: number
  runners: number
  lastBackupAt: string | null
  emailConfigured?: boolean | null
}

export interface SmtpSettingsUpdate {
  emailHost: string
  emailPort: number
  emailUseSsl: boolean
  emailAccount: string
  emailPassword: string
  fromEmail: string
  supportEmail: string
}

export interface InstallationBackup {
  name: string
  createdAt: string
  sizeBytes: number
  restoreCommand: string
  archiveSizeBytes: number | null
  archiveSha256: string | null
  apps?: InstallationBackupApp[]
  warnings?: string[]
}

export interface RemoteBackupApp {
  id: string
  name: string
  runner: string
}

export interface InstallationBackupApp {
  id: string
  kind: string
  sizeBytes: number
}

export interface AppRestoreStatus {
  state: string
  backup: string | null
  app: string | null
  startedAt: string | null
  finishedAt: string | null
  error: string | null
}

export interface InstallationUpdateRun {
  state: 'starting' | 'running' | 'succeeded' | 'failed' | 'unknown'
  requestedVersion: string | null
  fromVersion: string | null
  toVersion: string | null
  startedAtUtc: string | null
  finishedAtUtc: string | null
  exitCode: number | null
  recoveryBackup: string | null
  requestedBy: string | null
  message: string | null
  /** While running or after a failure: backup, download, restart or health. */
  step?: 'backup' | 'download' | 'restart' | 'health' | null
}

export interface InstallationUpdateStatus {
  currentVersion: string | null
  triggerAvailable: boolean
  run: InstallationUpdateRun | null
  log: string | null
  stale: boolean
  requestPending: boolean
  requestAgeSeconds: number | null
  hint: string | null
}

export interface InstallationBackupStatus {
  remoteApps?: RemoteBackupApp[]
  available: boolean
  lastAttemptAt: string | null
  lastSuccessAt: string | null
  lastError: string | null
  keep: number
  directory: string | null
  backupNowCommand: string
  backupRecipient: string | null
  /** Set only while the private key is still on the server; null when it is kept off the server. */
  backupKeyCommand: string | null
  /** The command that deletes the private key from the server; set with backupKeyCommand. */
  backupKeyRemoveCommand?: string | null
  backups: InstallationBackup[]
  appRestore?: AppRestoreStatus | null
  warnings?: string[]
  /** When the host timer next starts a backup, if the host reports it. */
  nextRunAt?: string | null
  nightlyTime?: string | null
  /** The host can start a backup requested from Studio. */
  triggerAvailable?: boolean
  requestPending?: boolean
  /** Set when the host has not picked up a backup request. */
  hint?: string | null
}

export interface RestoreCheckResult {
  state: string
  checkedAt: string | null
  message: string | null
  backup: string | null
  checks: string[]
  tables: number | null
  apps: number | null
  restoreSeconds: number | null
  encryptedFileTested: boolean
}

export interface RestoreCheckStatus {
  enabled: boolean
  schedule: 'daily' | 'weekly' | 'monthly'
  nextRunAt: string | null
  latest: RestoreCheckResult | null
  history: RestoreCheckResult[]
  triggerAvailable: boolean
  requestPending: boolean
}

export interface BackupStorageSummary {
  configured: boolean
  endpoint: string | null
  bucket: string | null
  region: string | null
  accessKeySet: boolean
  secretKeySet: boolean
  keep: number
}

export interface BackupStorageInput {
  endpoint: string
  bucket: string
  region: string
  accessKey: string
  secretKey: string | null
  keep: number
}

export interface RunnerBackupResult {
  runnerId: string
  runnerName: string
  startedAtUtc: string
  finishedAtUtc: string
  outcome: string
  where: string
  apps: number
  bytesAdded: number
  seconds: number
  errors: string[]
  offSite: boolean
}

export interface BackupResults {
  runners: RunnerBackupResult[]
  unreported: { runnerId: string; runnerName: string }[]
  server: { finishedAtUtc: string; outcome: string; archive: string | null; message: string | null; offSite: boolean } | null
}

export interface BackupAlertAddresses {
  webhookSet: boolean
  checkInSet: boolean
  offSiteVerifiedAt: string | null
}
