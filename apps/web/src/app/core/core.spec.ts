import { TestBed } from '@angular/core/testing';
import { HttpClient, HttpErrorResponse, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { describe, expect, it, beforeEach, afterEach, vi } from 'vitest';
import { AuthStore } from './auth';
import { authInterceptor } from './auth.interceptor';
import { AgentApi, contextPercent, describeContext, describeError, describeModelUsage, formatTokens, isActive, ModelView, TaskView } from './api';
import { cancelSpeech, createRecognizer, detectSpeech, speak, speakAndWait } from './speech';

describe('AuthStore', () => {
  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({});
  });

  it('stores a trimmed token for this tab and clears it on sign-out (FR-8.4)', () => {
    const auth = TestBed.inject(AuthStore);

    auth.signIn('  abc123  ');
    expect(auth.token()).toBe('abc123');
    expect(sessionStorage.getItem('agent.token')).toBe('abc123');

    auth.signOut();
    expect(auth.isSignedIn()).toBe(false);
    expect(sessionStorage.getItem('agent.token')).toBeNull();
  });

  it('refuses a blank token', () => {
    const auth = TestBed.inject(AuthStore);

    auth.signIn('   ');

    expect(auth.isSignedIn()).toBe(false);
  });

  it('keeps working when sessionStorage throws', () => {
    const spy = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    try {
      const auth = TestBed.inject(AuthStore);
      auth.signIn('in-memory-only');
      expect(auth.token()).toBe('in-memory-only');
    } finally {
      spy.mockRestore();
    }
  });
});

describe('authInterceptor', () => {
  let http: HttpClient;
  let controller: HttpTestingController;

  beforeEach(() => {
    sessionStorage.clear();
    TestBed.configureTestingModule({
      providers: [provideHttpClient(withInterceptors([authInterceptor])), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpClient);
    controller = TestBed.inject(HttpTestingController);
    TestBed.inject(AuthStore).signIn('secret-token');
  });

  afterEach(() => controller.verify());

  it('adds the bearer token to API calls (FR-8.4)', () => {
    http.get('/api/v1/tasks').subscribe();

    const request = controller.expectOne('/api/v1/tasks');
    expect(request.request.headers.get('Authorization')).toBe('Bearer secret-token');
    request.flush([]);
  });

  it('never sends the token to other origins', () => {
    http.get('https://example.com/data').subscribe();

    const request = controller.expectOne('https://example.com/data');
    expect(request.request.headers.has('Authorization')).toBe(false);
    request.flush({});
  });
});

describe('AgentApi', () => {
  let api: AgentApi;
  let controller: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(AgentApi);
    controller = TestBed.inject(HttpTestingController);
  });

  afterEach(() => controller.verify());

  it('submits a task with an idempotency key so retries are safe (FR-8.5)', () => {
    api.submitTask('summarize mail', 'key-1').subscribe();

    const request = controller.expectOne('/api/v1/tasks');
    expect(request.request.method).toBe('POST');
    expect(request.request.headers.get('Idempotency-Key')).toBe('key-1');
    expect(request.request.body).toEqual({ prompt: 'summarize mail' });
    request.flush({});
  });

  it('sends auto mode only when it is on (FR-1.7)', () => {
    api.submitTask('fix the tests', 'key-2', 'chat-1', true).subscribe();
    api.submitTask('just a question', 'key-3', 'chat-1').subscribe();

    const [auto, normal] = controller.match('/api/v1/tasks');
    expect(auto.request.body).toEqual({ prompt: 'fix the tests', conversationId: 'chat-1', autoApprove: true });
    expect(normal.request.body).toEqual({ prompt: 'just a question', conversationId: 'chat-1' });
    auto.flush({});
    normal.flush({});
  });

  it('sends real-machine mode only when it is on (FR-1.7)', () => {
    api.submitTask('run the build', 'key-4', 'chat-1', true, true).subscribe();

    const request = controller.expectOne('/api/v1/tasks');
    expect(request.request.body).toEqual({
      prompt: 'run the build',
      conversationId: 'chat-1',
      autoApprove: true,
      realMachine: true,
    });
    request.flush({});
  });

  it('approves and rejects through the approval endpoints (FR-9.7)', () => {
    api.approve('a1').subscribe();
    api.reject('a2').subscribe();

    expect(controller.expectOne('/api/v1/approvals/a1/approve').request.method).toBe('POST');
    expect(controller.expectOne('/api/v1/approvals/a2/reject').request.method).toBe('POST');
    controller.match(() => true).forEach((request) => request.flush({}));
  });

  it('confirms a schedule only when confirm is sent (FR-9.8)', () => {
    api.createSchedule('morning', '0 7 * * *', 'summarize').subscribe();

    const request = controller.expectOne('/api/v1/schedules');
    expect(request.request.body.confirm).toBe(true);
    request.flush({});
  });
});

describe('describeError', () => {
  it('maps status codes to plain messages without exposing response bodies', () => {
    const error = new HttpErrorResponse({ status: 403, error: 'secret detail' });
    expect(describeError(error)).toBe('Your token does not allow this action.');
    expect(describeError(error)).not.toContain('secret detail');
  });

  it('reports an unreachable API', () => {
    expect(describeError(new HttpErrorResponse({ status: 0 }))).toBe('The agent API cannot be reached.');
  });
});

describe('speech', () => {
  it('reports no support when the browser has no speech APIs', () => {
    expect(detectSpeech({})).toEqual({ recognition: false, synthesis: false });
    expect(createRecognizer({})).toBeNull();
    expect(speak('hello', {})).toBe(false);
  });

  it('detects recognition and synthesis when present', () => {
    class FakeRecognition {
      lang = '';
      interimResults = true;
      continuous = true;
      onresult = null;
      onerror = null;
      onend = null;
      start() {}
      stop() {}
    }
    const scope = {
      webkitSpeechRecognition: FakeRecognition,
      speechSynthesis: { speak: vi.fn() },
      SpeechSynthesisUtterance: class {
        constructor(public text: string) {}
      },
    };

    expect(detectSpeech(scope)).toEqual({ recognition: true, synthesis: true });
    const recognizer = createRecognizer(scope);
    expect(recognizer?.interimResults).toBe(false);
    expect(recognizer?.continuous).toBe(false);
  });

  it('reads text aloud through the browser synthesis API', () => {
    const synth = { speak: vi.fn() };
    const scope = {
      speechSynthesis: synth,
      SpeechSynthesisUtterance: class {
        constructor(public text: string) {}
      },
    };

    expect(speak('done', scope)).toBe(true);
    expect(synth.speak).toHaveBeenCalledTimes(1);
  });

  it('resolves voice-mode speech when the utterance ends', async () => {
    const utterances: Array<{ onend: (() => void) | null; onerror: (() => void) | null }> = [];
    const scope = {
      speechSynthesis: {
        speak: vi.fn((utterance: (typeof utterances)[number]) => {
          utterances.push(utterance);
        }),
        cancel: vi.fn(),
      },
      SpeechSynthesisUtterance: class {
        onend: (() => void) | null = null;
        onerror: (() => void) | null = null;
        constructor(public text: string) {}
      },
    };

    const finished = speakAndWait('hello', scope);
    utterances[0].onend?.();

    expect(await finished).toBe(true);
  });

  it('reports voice-mode speech as unavailable without the browser API', async () => {
    expect(await speakAndWait('hello', {})).toBe(false);
  });

  it('cancels speech in progress', () => {
    const synth = { speak: vi.fn(), cancel: vi.fn() };

    cancelSpeech({ speechSynthesis: synth });

    expect(synth.cancel).toHaveBeenCalledTimes(1);
  });
});

describe('context and usage labels (FR-4.3)', () => {
  it('shortens token counts', () => {
    expect(formatTokens(950)).toBe('950');
    expect(formatTokens(12_345)).toBe('12.3k');
    expect(formatTokens(32_000)).toBe('32k');
    expect(formatTokens(128_000)).toBe('128k');
    expect(formatTokens(1_500_000)).toBe('1.5M');
  });

  it('describes context use with a percentage, capped at 100', () => {
    expect(describeContext({ used: 8_000, limit: 32_000, trimmed: false })).toBe('8k / 32k tokens (25%)');
    expect(contextPercent({ used: 40_000, limit: 32_000, trimmed: true })).toBe(100);
  });

  it('shows only the count when the context size is unknown', () => {
    expect(describeContext({ used: 1_200, limit: 0, trimmed: false })).toBe('1.2k tokens');
    expect(contextPercent({ used: 1_200, limit: 0, trimmed: false })).toBe(0);
  });

  it('describes a model with its context size and today\'s use, with the budget when it has one', () => {
    const local: ModelView = {
      id: 'spark', provider: 'ollama', model: 'spark', enabled: true, supportsToolCalling: true,
      contextTokens: 32_000, configured: true, usedToday: 1_200, dailyTokenBudget: null,
    };
    expect(describeModelUsage(local)).toBe('Context 32k · 1.2k used today');
    expect(describeModelUsage({ ...local, dailyTokenBudget: 500_000, usedToday: 25_000 })).toBe('Context 32k · 25k / 500k today');
  });

  it('treats only queued and running tasks as active', () => {
    const task = { status: 'Running' } as TaskView;
    expect(isActive(task)).toBe(true);
    expect(isActive({ ...task, status: 'Queued' })).toBe(true);
    expect(isActive({ ...task, status: 'Done' })).toBe(false);
    expect(isActive({ ...task, status: 'WaitingApproval' })).toBe(false);
  });
});