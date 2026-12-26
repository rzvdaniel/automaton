export type SetupStepState = 'open' | 'done' | 'notNeeded'

export interface SetupGuideStep {
  id: string
  title: string
  detail: string
  state: SetupStepState
  canSkip: boolean
  actionLabel: string
  /** A Studio route. */
  actionPath: string
}

export interface SetupGuide {
  steps: SetupGuideStep[]
  doneCount: number
  total: number
  hidden: boolean
  finished: boolean
}
