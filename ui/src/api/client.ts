const API_BASE = '';

export function getAuthToken(): string | null {
  return localStorage.getItem('scheduler_jwt');
}

export function setAuthToken(token: string | null): void {
  if (token) {
    localStorage.setItem('scheduler_jwt', token);
  } else {
    localStorage.removeItem('scheduler_jwt');
  }
}

export function clearAuthAndNotify(): void {
  setAuthToken(null);
  localStorage.removeItem('scheduler_user');
  window.dispatchEvent(new Event('scheduler:unauthorized'));
}

export async function fetchJson<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getAuthToken();
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
    ...(init?.headers as Record<string, string> | undefined),
  };
  if (token) {
    headers.Authorization = `Bearer ${token}`;
  }

  const response = await fetch(`${API_BASE}${path}`, { ...init, headers });
  if (response.status === 401 && !path.includes('/api/auth/login')) {
    clearAuthAndNotify();
    throw new Error('Session expired. Please sign in again.');
  }

  if (!response.ok) {
    const body = await response.text();
    throw new Error(body || `Request failed (${response.status}): ${response.statusText}`);
  }

  if (response.status === 204) {
    return undefined as T;
  }

  return (await response.json()) as T;
}

export async function fetchText(path: string): Promise<string> {
  const token = getAuthToken();
  const headers: Record<string, string> = {};
  if (token) headers.Authorization = `Bearer ${token}`;
  const response = await fetch(`${API_BASE}${path}`, { headers });
  if (response.status === 401) {
    clearAuthAndNotify();
    throw new Error('Session expired. Please sign in again.');
  }
  if (!response.ok) throw new Error(`Request failed (${response.status})`);
  return response.text();
}

export interface AgentDto {
  id: string;
  name: string;
  hostName: string;
  osPlatform: string;
  architecture: string;
  isCoLocated: boolean;
  status: string;
  capabilitiesJson: string;
  queuesJson: string;
  lastHeartbeatUtc?: string;
  registeredAtUtc?: string;
}

export interface AgentEnvironmentDto {
  id: string;
  agentId: string;
  agentName: string;
  name: string;
  displayName: string;
  runtime: string;
  version?: string;
  workspacePath: string;
  status: string;
  diagnosticsJson: string;
  createdAtUtc: string;
}

export interface WorkflowStepDto {
  id: string;
  stepKey: string;
  name: string;
  stepType: string;
  joinCondition: string;
  onFailure: string;
  timeoutSeconds: number;
  positionX?: number;
  positionY?: number;
  isSoftDisabled?: boolean;
  priority?: number;
  retryPolicyJson?: string;
  requiredResourcesJson?: string;
  successExitCodes?: string | null;
  logMatchPattern?: string | null;
  logMatchIndicatesFailure?: boolean;
  preconditionExpression?: string | null;
  inputsJson?: string;
  outputsJson?: string;
  targetSelectorJson?: string;
}

export interface WorkflowDto {
  id: string;
  key: string;
  name: string;
  description: string;
  version: number;
  isActive: boolean;
  isHeld?: boolean;
  slaDeadlineTime?: string | null;
  slaTimeZoneId?: string;
  slaMaxDurationMinutes?: number | null;
  slaWarningPercent?: number;
  folderPath?: string;
  tagsJson?: string;
  isArchived?: boolean;
  variablesJson?: string;
  steps: WorkflowStepDto[];
  dependencies: { stepId: string; dependsOnStepId: string; condition: string }[];
}

export interface WorkflowRunDto {
  id: string;
  workflowId: string;
  workflowKey?: string;
  workflowName?: string;
  workflowVersion: number;
  triggerType: string;
  triggeredBy: string;
  status: string;
  slaDeadlineUtc?: string | null;
  slaStatus?: string;
  variablesSnapshotJson?: string;
  queuedAtUtc: string;
  startedAtUtc?: string;
  completedAtUtc?: string;
  errorMessage?: string;
  stepRuns?: {
    id: string;
    stepId?: string;
    stepKey: string;
    attempt?: number;
    priority?: number;
    assignedQueue?: string | null;
    status: string;
    exitCode?: number;
    nextRetryAtUtc?: string | null;
    startedAtUtc?: string;
    completedAtUtc?: string;
    errorMessage?: string;
    outputsJson?: string;
    logChunkCount: number;
  }[];
}

export interface AlertInstanceDto {
  id: string;
  eventType: string;
  severity: string;
  status: string;
  title: string;
  message: string;
  workflowId?: string | null;
  workflowRunId?: string | null;
  stepRunId?: string | null;
  agentId?: string | null;
  acknowledgedBy?: string | null;
  resolvedBy?: string | null;
  createdAtUtc: string;
}

export interface AlertRuleDto {
  id: string;
  name: string;
  workflowId?: string | null;
  eventType: string;
  channelType: string;
  targetConfigJson: string;
  isEnabled: boolean;
  createdAtUtc: string;
}

export interface HolidayDto {
  id: string;
  holidayDate: string;
  name: string;
}

export interface CalendarDto {
  id: string;
  code: string;
  name: string;
  description: string;
  timeZoneId: string;
  isActive?: boolean;
  holidayCount: number;
  holidays?: HolidayDto[];
}

export interface FormatGuessDto {
  detectedFormat: string;
  delimiter?: string;
  hasHeader: boolean;
  columns: string[];
  fixedWidths?: number[];
  usedLlmAssistant: boolean;
  requiresUserConfirmation: boolean;
  notes?: string;
}

export interface ConnectionTestResultDto {
  success: boolean;
  latencyMs: number;
  details?: string;
  error?: string;
}
