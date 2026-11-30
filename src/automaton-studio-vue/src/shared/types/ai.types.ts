/**
 * AI integration type definitions
 * Matches backend DTOs and MCP models
 */

// ============================================
// Conversation Modes
// ============================================

export const ConversationMode = {
  /** AI implements everything autonomously without pausing for user approval. Default. */
  Autonomous: 'autonomous',
  /** AI proposes a plan, waits for confirmation, then implements stage by stage. */
  HumanInTheMiddle: 'human-in-the-middle',
} as const

export type ConversationModeType = (typeof ConversationMode)[keyof typeof ConversationMode]

// ============================================
// AI Providers and Models
// ============================================

export interface AiProvider {
  providerName: string
  displayName: string
  description?: string
  iconName?: string
  apiKeyHelpUrl?: string
  isActive?: boolean
  hasStoredKeys: boolean
  hasSystemKey: boolean
  storedKeyCount: number
  hasEnvironmentKey: boolean
  supportedModels: string[]
  modelDisplayNames?: Record<string, string>
  defaultModel?: string // The default model marked in admin (IsDefault = true)
  storedKeys?: AiApiKey[]
}

export interface AiApiKey {
  id: string
  name: string
  providerName: string
  description?: string
  baseUrl?: string
  createdAt: string
  lastUsedAt?: string
  isActive: boolean
}

export interface AiModel {
  id: string
  name: string
  displayName?: string
  provider: string
  contextWindow?: number
  supportsStreaming?: boolean
}

// ============================================
// Conversation Request/Response
// ============================================

export interface ConversationMessage {
  role: 'system' | 'user' | 'assistant' | 'tool'
  content: string
  toolCallId?: string
  toolName?: string
  // Token usage (from AI provider)
  inputTokens?: number
  outputTokens?: number
  model?: string
  /** Chain-of-thought from thinking models (e.g. Moonshot kimi-k2.5). Null for standard models. */
  reasoningContent?: string
}

export interface StreamConversationRequest {
  conversationId?: string
  provider: string
  model?: string
  message: string
  systemPrompt?: string
  history?: ConversationMessage[]
  context?: Record<string, any>
  sessionId?: string
  resourceType?: string
  resourceId?: string
  language?: string
  /** Conversation mode: "autonomous" (default) or "human-in-the-middle". */
  mode?: ConversationModeType | string
}

// ============================================
// SSE Event Types
// ============================================

export type SseEventType = 'update' | 'done' | 'error' | 'cancelled'

export interface SseConversationUpdate {
  conversationId: string
  messages: ConversationMessage[]
  toolCalls: ToolCall[]
  toolResults: ToolResult[]
  timestamp: string
  effectiveVerificationStrategy?: string
  effectiveExecutionPolicy?: string
}

export interface SseDoneEvent {
  conversationId: string
  sessionId?: string
  model?: string
  effectiveVerificationStrategy?: string
  effectiveExecutionPolicy?: string
  success: boolean
}

export interface SseErrorEvent {
  error: string
  errorCode?: string
}

// ============================================
// Tool Calling
// ============================================

export interface ToolCall {
  id: string
  name: string // Backend normalized format (works for all AI providers)
  arguments: Record<string, any> // Backend normalized format
}

export interface ToolResult {
  toolCallId: string
  content: string
  isError?: boolean
}

// ============================================
// Chat UI Types
// ============================================

export type ChatMessageRole = 'user' | 'assistant' | 'system'
export type ChatMessageType =
  | 'text'
  | 'reasoning'
  | 'toolExecution'
  | 'uiTestResult'
  | 'codeSuccess'
  | 'codeError'
  | 'generating'
  | 'system'
  | 'planApproval'
  | 'instructionUpdate'

// Payload embedded in a planApproval message
export interface PlanData {
  planType: 'implementation' | 'stage_complete'
  title: string
  summary: string
  planFile?: string
  components?: Array<{ name: string; description?: string; responsibility?: string }>
  techDecisions?: Array<{ decision: string; rationale?: string }>
  stages?: Array<{ name: string; description?: string; complexity?: string; estimatedComplexity?: string }>
  stageIndex?: number
  stageSummary?: string
  awaitingApproval: boolean
}

export interface ChatMessage {
  id: string
  role: ChatMessageRole
  content: string
  type?: ChatMessageType
  timestamp: Date
  
  // For tool execution messages
  toolName?: string
  toolArgs?: any
  toolStatus?: 'executing' | 'completed' | 'error'
  toolResult?: any
  uiTestResult?: UiToolExecutionFeedback
  
  // For plan approval cards
  planData?: PlanData
  
  // For instruction update notifications
  instructionNotification?: string
  
  // For code generation messages
  generatedCode?: string
  language?: string
  codeId?: string
  
  // For error messages
  error?: string
  errorCode?: string
  
  // For streaming messages
  isStreaming?: boolean
  
  // Token usage
  inputTokens?: number
  outputTokens?: number
  totalTokens?: number
  model?: string

  /** Chain-of-thought from thinking models (e.g. Moonshot kimi-k2.5). Null for standard models. */
  reasoningContent?: string
}

export interface UiToolExecutionFeedback {
  success: boolean
  action: string
  details?: string
  value?: string
  error?: string
  logCount?: number
  snapshotTitle?: string
  toolResult?: unknown
}

export interface ApplicationEvent {
  id: string
  appId: string
  level: string
  category: string
  eventType: string
  message: string
  metadataJson?: string
  actorUserId?: string
  createdAtUtc: string
}

export interface ApplicationEventPage {
  items: ApplicationEvent[]
  totalCount: number
  page: number
  pageSize: number
  totalPages: number
}

export interface ApplicationEventFilter {
  category?: string
  level?: string
  from?: string
  to?: string
  page?: number
  pageSize?: number
}
