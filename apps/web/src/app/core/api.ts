import { HttpClient, HttpErrorResponse, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';

export type TaskStatus = 'Queued' | 'Running' | 'WaitingApproval' | 'Done' | 'Failed' | 'Cancelled';

export interface LoginResult {
  token: string;
  expiresAt: string;
}

export interface TaskView {
  id: string;
  status: TaskStatus;
  prompt: string;
  result: string | null;
  error: string | null;
  createdAt: string;
  updatedAt: string;
  conversationId: string | null;
  /** The model that wrote the reply, once the task is done. */
  model: string | null;
  /** The model the person picked when the task ran. Null means automatic. */
  modelRequested: string | null;
  /** True when the task ran in auto mode: changes ran without asking. */
  autoApprove?: boolean;
  /** True when the task ran its commands on the host computer instead of the sandbox. */
  realMachine?: boolean;
}

export interface ApprovalView {
  id: string;
  kind: string;
  target: string;
  status: string;
  createdAt: string;
  expiresAt: string;
  resultSummary: string | null;
  /** What a held agent tool call would use (for example path and content). Sent only to someone who can approve. */
  arguments?: Record<string, string> | null;
}

/** The arguments of a held call as a list for display, or an empty list when there are none. */
export function heldArguments(approval: ApprovalView): { key: string; value: string }[] {
  return Object.entries(approval.arguments ?? {}).map(([key, value]) => ({ key, value }));
}

export interface AuditView {
  id: string;
  time: string;
  actor: string;
  action: string;
  target: string;
  result: string;
  traceId: string | null;
}

export interface SchedulePreview {
  cron: string;
  nextRuns: string[];
}

export interface ScheduleView {
  id: string;
  name: string;
  cron: string;
  enabled: boolean;
}

export interface ToolView {
  name: string;
  sideEffect: 'ReadOnly' | 'Write' | 'ExternalSend';
  requiredInputs: string[];
}

export interface ModelView {
  id: string;
  provider: string;
  model: string;
  enabled: boolean;
  /** Null for models found from the provider, whose abilities are not known in advance. */
  supportsToolCalling: boolean | null;
  contextTokens: number;
  configured: boolean;
}

export interface ModelListView {
  /** The model the person picked, or null for automatic. */
  selected: string | null;
  /** Configured profiles, in fallback order. */
  models: ModelView[];
  /** Models the providers offer that are not configured. Picking one uses a temporary profile. */
  available: ModelView[];
}

export interface GeneratedToolView {
  name: string;
  domain: string;
  sideEffect: string;
  purpose: string;
  promotedAt: string;
}

/** Typed client for the agent API. Calls use a relative base path, and the interceptor adds the token. */
@Injectable({ providedIn: 'root' })
export class AgentApi {
  private readonly http = inject(HttpClient);
  private readonly base = '/api/v1';

  /** Reads text aloud with the Google voice. The result is a WAV file. */
  speech(text: string): Observable<Blob> {
    return this.http.post(`${this.base}/speech`, { text }, { responseType: 'blob' });
  }

  /** Signs in with the owner's username and password. The result is a session token for this tab. */
  login(username: string, password: string): Observable<LoginResult> {
    return this.http.post<LoginResult>(`${this.base}/auth/login`, { username, password });
  }

  /**
   * Sends a task. With autoApprove, changes run without asking. With realMachine, commands run on the host computer
   * instead of the sandbox. The server allows both only for an admin.
   */
  submitTask(
    prompt: string,
    idempotencyKey: string,
    conversationId?: string,
    autoApprove = false,
    realMachine = false,
  ): Observable<TaskView> {
    const body: { prompt: string; conversationId?: string; autoApprove?: boolean; realMachine?: boolean } = { prompt };
    if (conversationId) {
      body.conversationId = conversationId;
    }
    if (autoApprove) {
      body.autoApprove = true;
    }
    if (realMachine) {
      body.realMachine = true;
    }
    return this.http.post<TaskView>(`${this.base}/tasks`, body, { headers: { 'Idempotency-Key': idempotencyKey } });
  }

  getTask(id: string): Observable<TaskView> {
    return this.http.get<TaskView>(`${this.base}/tasks/${id}`);
  }

  listTasks(limit = 20): Observable<TaskView[]> {
    return this.http.get<TaskView[]>(`${this.base}/tasks`, { params: new HttpParams().set('limit', limit) });
  }

  listApprovals(status = 'Pending'): Observable<ApprovalView[]> {
    return this.http.get<ApprovalView[]>(`${this.base}/approvals`, { params: new HttpParams().set('status', status) });
  }

  getApproval(id: string): Observable<ApprovalView> {
    return this.http.get<ApprovalView>(`${this.base}/approvals/${id}`);
  }

  approve(id: string): Observable<ApprovalView> {
    return this.http.post<ApprovalView>(`${this.base}/approvals/${id}/approve`, null);
  }

  reject(id: string): Observable<ApprovalView> {
    return this.http.post<ApprovalView>(`${this.base}/approvals/${id}/reject`, null);
  }

  listAudit(limit = 100): Observable<AuditView[]> {
    return this.http.get<AuditView[]>(`${this.base}/audit`, { params: new HttpParams().set('limit', limit) });
  }

  previewSchedule(cron: string): Observable<SchedulePreview> {
    return this.http.post<SchedulePreview>(`${this.base}/schedules/preview`, { cron, count: 3 });
  }

  createSchedule(name: string, cron: string, prompt: string): Observable<ScheduleView> {
    return this.http.post<ScheduleView>(`${this.base}/schedules`, { name, cron, prompt, confirm: true });
  }

  listSchedules(): Observable<ScheduleView[]> {
    return this.http.get<ScheduleView[]>(`${this.base}/schedules`);
  }

  listTools(): Observable<ToolView[]> {
    return this.http.get<ToolView[]>(`${this.base}/tools`);
  }

  listModels(): Observable<ModelListView> {
    return this.http.get<ModelListView>(`${this.base}/models`);
  }

  /** Picks the model to try first. Null returns to automatic. The other models stay as fallback. */
  selectModel(profileId: string | null): Observable<ModelListView> {
    return this.http.put<ModelListView>(`${this.base}/models/selection`, { profileId });
  }

  listGeneratedTools(): Observable<GeneratedToolView[]> {
    return this.http.get<GeneratedToolView[]>(`${this.base}/tools/generated`);
  }
}

/** Turns an HTTP error into a short message. Response bodies are never shown, because they could echo secrets. */
export function describeError(error: unknown): string {
  if (error instanceof HttpErrorResponse) {
    if (error.status === 401) return 'Sign in with a valid token.';
    if (error.status === 403) return 'Your token does not allow this action.';
    if (error.status === 409) return 'That item cannot be changed in its current state.';
    if (error.status === 0) return 'The agent API cannot be reached.';
    return `The request failed (HTTP ${error.status}).`;
  }
  return 'Something went wrong.';
}
