import { DatePipe } from '@angular/common';
import { Component, DestroyRef, ElementRef, OnInit, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { AuthStore } from '../../core/auth';
import { interval, switchMap, startWith } from 'rxjs';
import { renderMarkdown } from '../../core/markdown';
import {
  AgentApi,
  ApprovalView,
  ModelView,
  TaskView,
  contextPercent,
  describeContext,
  describeError,
  describeModelUsage,
  heldArguments,
  isActive,
} from '../../core/api';
import { cancelSpeech, createRecognizer, detectSpeech, speakAndWait, SpeechRecognitionLike } from '../../core/speech';

type VoiceState = 'idle' | 'listening' | 'thinking' | 'speaking';

// The current chat survives a page reload in this browser tab. Storage can be blocked, so it is optional.
const CONVERSATION_KEY = 'agent.conversation';
const HISTORY_KEY = 'agent.history';

// On phones the history starts closed, and the choice is not remembered, because it is a drawer over the chat.
function isPhone(): boolean {
  return globalThis.matchMedia?.('(max-width: 720px)').matches ?? false;
}

function loadHistoryOpen(): boolean {
  if (isPhone()) {
    return false;
  }
  try {
    return localStorage.getItem(HISTORY_KEY) !== 'closed';
  } catch {
    return true;
  }
}

// Approval ids appear in the agent's replies as "Waiting for approval: <id>".
const APPROVAL_ID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi;

const TARGET_LABELS: Record<string, string> = {
  workspace_edit: 'Edit a file',
  workspace_create: 'Create a file',
  workspace_run: 'Run a script',
};

const TITLE_LENGTH = 48;

// Longer replies are cut when spoken. The full text stays on the screen.
const MAX_SPOKEN_CHARACTERS = 1200;

function loadConversationId(): string {
  try {
    const saved = sessionStorage.getItem(CONVERSATION_KEY);
    if (saved) {
      return saved;
    }
  } catch {
    // Storage unavailable. A fresh chat is used for this page only.
  }
  const id = crypto.randomUUID();
  saveConversationId(id);
  return id;
}

function saveConversationId(id: string): void {
  try {
    sessionStorage.setItem(CONVERSATION_KEY, id);
  } catch {
    // Storage unavailable. The chat still works until the page reloads.
  }
}

interface ChatSummary {
  id: string;
  title: string;
  updatedAt: string;
}

@Component({
  selector: 'app-tasks',
  imports: [FormsModule, DatePipe, RouterLink],
  template: `
    <div class="chat-shell" [class.collapsed]="!historyOpen()">
      @if (historyOpen()) {
        <div class="history-scrim" (click)="toggleHistory()"></div>
        <aside class="sidebar">
          <button type="button" class="new-chat" (click)="newChat()">+ New chat</button>
          <nav class="mobile-nav" aria-label="Main">
            <a routerLink="/approvals">Approvals</a>
            <a routerLink="/schedules">Schedules</a>
            <a routerLink="/workspace">Workspace</a>
            <a routerLink="/tools">Tools</a>
            <a routerLink="/audit">Audit</a>
            <button type="button" class="secondary" (click)="signOut()">Sign out</button>
          </nav>
          <p class="section-label">Chats</p>
          @if (conversations().length === 0) {
            <p class="muted small">Your chats appear here.</p>
          }
          <ul class="chat-list">
            @for (chat of conversations(); track chat.id) {
              <li>
                <button
                  type="button"
                  class="chat-item"
                  [class.active]="chat.id === conversationId()"
                  (click)="openChat(chat.id)"
                >
                  <span class="chat-title">{{ chat.title }}</span>
                  <span class="chat-time">{{ chat.updatedAt | date: 'MMM d, HH:mm' }}</span>
                </button>
              </li>
            }
          </ul>
        </aside>
      }

      <section class="chat-main">
        <header class="chat-header">
          <button
            type="button"
            class="icon-button history-toggle"
            (click)="toggleHistory()"
            [attr.aria-expanded]="historyOpen()"
            [attr.aria-label]="historyOpen() ? 'Hide chat history' : 'Show chat history'"
            [attr.title]="historyOpen() ? 'Hide chat history' : 'Show chat history'"
          >☰</button>
          <span class="chat-heading">{{ currentTitle() }}</span>
          @if (hasModels()) {
            <select class="model-select" aria-label="Model" title="Model to try first" (change)="chooseModel($any($event.target).value)">
              <option value="" [selected]="selectedModel() === null">Automatic</option>
              @if (models().length > 0) {
                <optgroup label="Configured">
                  @for (model of models(); track model.id) {
                    <option
                      [value]="model.id"
                      [disabled]="!model.enabled"
                      [selected]="selectedModel() === model.id"
                      [attr.title]="describeModelUsage(model)"
                    >
                      {{ model.model }} · {{ describeModelUsage(model) }}
                    </option>
                  }
                </optgroup>
              }
              @for (group of availableGroups(); track group.provider) {
                <optgroup [label]="'Available from ' + group.provider">
                  @for (model of group.models; track model.id) {
                    <option [value]="model.id" [selected]="selectedModel() === model.id" [attr.title]="describeModelUsage(model)">
                      {{ model.model }} · {{ describeModelUsage(model) }}
                    </option>
                  }
                </optgroup>
              }
            </select>
          }
          <button
            type="button"
            class="auto-toggle"
            [class.on]="autoMode()"
            (click)="toggleAutoMode()"
            [attr.aria-pressed]="autoMode()"
            title="Auto mode: the agent's changes run without asking"
          >Auto {{ autoMode() ? 'on' : 'off' }}</button>
          <button
            type="button"
            class="auto-toggle host-toggle"
            [class.on]="realMachine()"
            (click)="toggleRealMachine()"
            [attr.aria-pressed]="realMachine()"
            title="Real machine: commands and scripts run on this computer instead of the sandbox"
          >Real machine {{ realMachine() ? 'on' : 'off' }}</button>
        </header>
        @if (autoMode()) {
          <p class="auto-note small">Auto mode is on. File changes, script runs, and web fetches run without asking.</p>
        }
        @if (realMachine()) {
          <p class="auto-note host-note small">Real machine is on. Commands and scripts run on this computer in PowerShell, with network, not in the sandbox.</p>
        }
        <div class="thread" #thread (scroll)="onThreadScroll()">
          @if (messages().length === 0) {
            <div class="empty">
              <h2>What can I help you with?</h2>
              <p class="muted">Ask a question, or ask me to read, search, or change files in your workspace.</p>
            </div>
          }

          @for (task of messages(); track task.id) {
            <div class="turn">
              @if (isSystemNote(task.prompt)) {
                <p class="system-note muted">Approved change applied. The agent is continuing.</p>
              } @else {
                <div class="user-row">
                  <div class="user-bubble">{{ task.prompt }}</div>
                </div>
              }

              <div class="assistant-row">
                @if (task.activity && task.activity.length > 0) {
                  <details class="activity" [open]="isActive(task)">
                    <summary class="muted small">
                      @if (isActive(task)) {
                        Working · {{ task.activity.length }} {{ task.activity.length === 1 ? 'step' : 'steps' }}
                      } @else {
                        Show steps ({{ task.activity.length }})
                      }
                    </summary>
                    <ol class="steps">
                      @for (step of task.activity; track $index) {
                        <li class="step" [class]="'step step-' + step.kind">
                          <span class="step-kind">{{ step.kind === 'tool' ? 'Tool' : step.kind === 'thinking' ? 'Thinking' : 'Said' }}</span>
                          <span class="step-text">{{ step.text }}</span>
                        </li>
                      }
                    </ol>
                  </details>
                } @else if (isActive(task)) {
                  <p class="muted thinking">{{ task.status === 'Queued' ? 'Waiting to start…' : 'Starting…' }}</p>
                }

                @if (task.result) {
                  <div class="result" [innerHTML]="render(task.result)"></div>
                  @if (canSpeak) {
                    <button type="button" class="link" (click)="read(task.result)">Read aloud</button>
                  }
                }

                @if (task.context; as context) {
                  <div class="context-use small muted" [attr.title]="'Context used on the latest model call'">
                    <span class="context-track" aria-hidden="true">
                      <span class="context-fill" [style.width.%]="contextPercent(context)" [class.high]="contextPercent(context) >= 80"></span>
                    </span>
                    <span>Context: {{ describeContext(context) }}</span>
                    @if (context.trimmed) {
                      <span>· older tool output shortened to fit</span>
                    }
                  </div>
                }

                @if (task.model) {
                  <p class="answered-by muted small">Answered by {{ modelLabel(task.model) }}</p>
                }
                @if (task.modelRequested && task.model && task.model !== task.modelRequested) {
                  <p class="fallback-note small" role="status">
                    You picked {{ modelLabel(task.modelRequested) }}, but it could not answer, so {{ modelLabel(task.model) }} replied.
                  </p>
                }

                @for (id of approvalIdsOf(task.result); track id) {
                  @if (approvals().get(id); as approval) {
                    <div class="approval-card">
                      <div class="row between">
                        <strong>Approval needed: {{ label(approval.target) }}</strong>
                        <span class="badge">{{ approval.status }}</span>
                      </div>
                      @if (approval.status === 'Pending') {
                        <p class="muted small">Nothing runs until you approve. Expires {{ approval.expiresAt | date: 'short' }}.</p>
                        @if (heldArguments(approval).length > 0) {
                          <dl class="held-call">
                            @for (entry of heldArguments(approval); track entry.key) {
                              <dt>{{ entry.key }}</dt>
                              <dd><pre>{{ entry.value }}</pre></dd>
                            }
                          </dl>
                        }
                        <div class="row">
                          <button type="button" (click)="decide(approval.id, true)" [disabled]="busy()">Approve</button>
                          <button type="button" class="secondary" (click)="decide(approval.id, false)" [disabled]="busy()">Reject</button>
                        </div>
                      } @else {
                        <p class="muted small">{{ approval.resultSummary ?? approval.status }}</p>
                      }
                    </div>
                  }
                }

                @if (task.error) {
                  <p class="error">Failed: {{ task.error }}</p>
                }
              </div>
            </div>
          }
        </div>

        @if (error()) {
          <p class="error bar" role="alert">{{ error() }}</p>
        }

        @if (voiceMode()) {
          <div class="voice-bar" role="status" aria-live="polite">
            <span
              class="orb"
              [class.listening]="voiceState() === 'listening'"
              [class.thinking]="voiceState() === 'thinking'"
              [class.speaking]="voiceState() === 'speaking'"
              aria-hidden="true"
            ></span>
            <span class="voice-label">{{ voiceLabel() }}</span>
            <button type="button" class="secondary end-voice" (click)="stopVoice()">End voice</button>
          </div>
        }

        <form class="composer" (ngSubmit)="submit()">
          <textarea
            name="prompt"
            rows="2"
            maxlength="4000"
            placeholder="How can I help you today?"
            aria-label="Message the agent"
            [(ngModel)]="prompt"
            (keydown.enter)="onEnter($event)"
          ></textarea>
          <div class="composer-actions">
            <span class="composer-hint muted">Enter to send · Shift+Enter for a new line</span>
            @if (canListen) {
              <button
                type="button"
                class="icon-button"
                [class.active]="voiceMode()"
                (click)="toggleVoice()"
                [attr.aria-label]="voiceMode() ? 'End voice mode' : 'Start voice mode'"
                [attr.title]="voiceMode() ? 'End voice mode' : 'Talk with the agent (voice mode)'"
              >🎙</button>
            }
            <button type="submit" class="send" aria-label="Send" [disabled]="busy() || prompt.trim().length === 0">↑</button>
          </div>
        </form>
        <p class="footnote muted">Kesara Agent can make mistakes. Check important results before you act on them.</p>
      </section>
    </div>
  `,
  styles: [
    `
      .chat-shell {
        display: grid;
        grid-template-columns: 260px 1fr;
        height: 100vh;
        margin: 0;
        background: var(--bg);
      }
      .history-scrim,
      .mobile-nav {
        display: none;
      }
      .sidebar {
        border-right: 1px solid rgba(127, 127, 127, 0.25);
        padding: 0.75rem;
        overflow-y: auto;
        background: var(--panel);
      }
      .new-chat {
        width: 100%;
        margin-bottom: 0.75rem;
      }
      .section-label {
        font-size: 0.75rem;
        text-transform: uppercase;
        letter-spacing: 0.04em;
        opacity: 0.6;
        margin: 0.5rem 0;
      }
      .chat-list {
        list-style: none;
        padding: 0;
        margin: 0;
      }
      .chat-item {
        width: 100%;
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        text-align: left;
        background: transparent;
        color: inherit;
        border: none;
        border-radius: 8px;
        padding: 0.5rem 0.6rem;
        margin-bottom: 0.2rem;
        cursor: pointer;
      }
      .chat-item:hover,
      .chat-item.active {
        background: rgba(127, 127, 127, 0.15);
      }
      .chat-title {
        font-size: 0.92rem;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
        max-width: 100%;
      }
      .chat-time {
        font-size: 0.72rem;
        opacity: 0.6;
      }
      /* The header stays on top and only the thread scrolls. min-height: 0 lets the thread shrink inside the column. */
      .chat-main {
        display: flex;
        flex-direction: column;
        min-width: 0;
        min-height: 0;
        height: 100%;
        overflow: hidden;
      }
      .thread {
        flex: 1;
        min-height: 0;
        overflow-y: auto;
        padding: 1.5rem clamp(1rem, 6vw, 4rem);
      }
      .empty {
        text-align: center;
        margin-top: 15vh;
      }
      .turn {
        max-width: 760px;
        margin: 0 auto 1.5rem;
      }
      .user-row {
        display: flex;
        justify-content: flex-end;
      }
      .user-bubble {
        background: var(--user-bubble);
        border-radius: 18px;
        padding: 0.6rem 0.9rem;
        max-width: 80%;
        white-space: pre-wrap;
      }
      .assistant-row {
        margin-top: 0.75rem;
        line-height: 1.6;
      }
      .system-note {
        text-align: center;
        font-size: 0.85rem;
        margin: 0.5rem 0;
      }
      .thinking {
        font-style: italic;
      }
      .activity {
        margin: 0 0 0.5rem;
      }
      .activity summary {
        cursor: pointer;
      }
      .steps {
        list-style: none;
        margin: 0.4rem 0 0;
        padding: 0 0 0 0.75rem;
        border-left: 2px solid var(--border);
        max-height: 360px;
        overflow-y: auto;
      }
      .step {
        font-size: 0.85rem;
        line-height: 1.45;
        padding: 0.2rem 0;
        white-space: pre-wrap;
        overflow-wrap: anywhere;
      }
      .step-kind {
        opacity: 0.6;
        font-size: 0.7rem;
        font-style: normal;
        text-transform: uppercase;
        letter-spacing: 0.04em;
        margin-right: 0.4rem;
      }
      .step-thinking .step-text {
        font-style: italic;
        opacity: 0.75;
      }
      .step-tool .step-text {
        font-family: ui-monospace, Consolas, monospace;
        font-size: 0.8rem;
      }
      .context-use {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: 0.4rem;
        margin-top: 0.35rem;
      }
      .context-track {
        width: 80px;
        height: 6px;
        border-radius: 3px;
        background: var(--border);
        overflow: hidden;
      }
      .context-fill {
        display: block;
        height: 100%;
        background: currentColor;
      }
      .context-fill.high {
        background: #d97706;
      }
      .chat-header {
        height: 52px;
        display: flex;
        align-items: center;
        padding: 0 20px;
        border-bottom: 1px solid var(--border);
        flex-shrink: 0;
      }
      .chat-shell.collapsed {
        grid-template-columns: 1fr;
      }
      .history-toggle {
        margin: 0 10px 0 0;
        font-size: 1.1rem;
        flex-shrink: 0;
      }
      .model-select {
        width: auto;
        max-width: 220px;
        margin: 0 0 0 auto;
        padding: 4px 8px;
        font-size: 0.85rem;
        flex-shrink: 0;
      }
      .auto-toggle {
        flex-shrink: 0;
        padding: 4px 10px;
        font-size: 0.85rem;
        border: 1px solid var(--border);
        border-radius: 999px;
        background: transparent;
        color: var(--muted);
        cursor: pointer;
      }
      .auto-toggle.on {
        border-color: var(--accent);
        background: var(--accent-soft);
        color: var(--accent);
      }
      .host-toggle.on {
        border-color: var(--danger);
        background: transparent;
        color: var(--danger);
      }
      .host-note {
        color: var(--danger);
      }
      .auto-note {
        margin: 0;
        padding: 6px 16px;
        color: var(--accent);
        background: var(--accent-soft);
      }
      .chat-heading {
        flex: 1;
        min-width: 0;
        font-weight: 500;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }
      .composer {
        max-width: 760px;
        width: calc(100% - 2rem);
        margin: 0 auto;
        border: 1px solid var(--border);
        border-radius: 18px;
        background: var(--panel);
        padding: 12px 14px 8px;
        box-shadow: 0 2px 10px rgba(0, 0, 0, 0.12);
      }
      .composer textarea {
        width: 100%;
        border: none;
        background: transparent;
        color: inherit;
        resize: none;
        font: inherit;
        outline: none;
        padding: 4px 2px;
        margin: 0;
      }
      .composer textarea:focus {
        box-shadow: none;
      }
      .composer-actions {
        display: flex;
        justify-content: flex-end;
        gap: 8px;
        align-items: center;
        margin-top: 4px;
      }
      .composer-hint {
        margin-right: auto;
        font-size: 0.75rem;
      }
      .icon-button,
      .send {
        width: 34px;
        height: 34px;
        padding: 0;
        margin: 0;
        border-radius: 999px;
        display: inline-flex;
        align-items: center;
        justify-content: center;
        font-size: 1rem;
      }
      .icon-button {
        background: transparent;
        color: var(--muted);
        border: none;
      }
      .icon-button.active {
        background: var(--accent-soft);
        color: var(--accent);
      }
      .voice-bar {
        max-width: 760px;
        width: calc(100% - 2rem);
        margin: 0 auto 0.5rem;
        display: flex;
        align-items: center;
        gap: 10px;
        padding: 8px 12px;
        border-radius: 999px;
        background: var(--panel);
        border: 1px solid var(--border);
      }
      .voice-label {
        flex: 1;
        font-size: 0.9rem;
      }
      .end-voice {
        margin: 0;
        padding: 4px 12px;
        font-size: 0.85rem;
      }
      .orb {
        width: 14px;
        height: 14px;
        border-radius: 50%;
        background: var(--muted);
        flex-shrink: 0;
      }
      .orb.listening {
        background: var(--accent);
        animation: orb-pulse 1.2s ease-in-out infinite;
      }
      .orb.thinking {
        background: var(--muted);
        animation: orb-pulse 2.4s ease-in-out infinite;
      }
      .orb.speaking {
        background: #6ea8fe;
        animation: orb-pulse 0.9s ease-in-out infinite;
      }
      @keyframes orb-pulse {
        0%,
        100% {
          transform: scale(0.8);
          opacity: 0.6;
        }
        50% {
          transform: scale(1.25);
          opacity: 1;
        }
      }
      @media (prefers-reduced-motion: reduce) {
        .orb {
          animation: none !important;
        }
      }
      .send {
        background: var(--accent);
        color: #fff;
        font-weight: 600;
      }
      .bar {
        max-width: 760px;
        margin: 0.5rem auto;
      }
      .footnote {
        text-align: center;
        font-size: 0.75rem;
        margin: 0.4rem 0 0.6rem;
      }
      .link {
        background: none;
        border: none;
        color: inherit;
        text-decoration: underline;
        padding: 0.2rem 0;
        cursor: pointer;
        font: inherit;
        font-size: 0.85rem;
      }
      .small {
        font-size: 0.85rem;
      }
      .answered-by {
        margin: 0.4rem 0 0;
      }
      .fallback-note {
        margin: 0.3rem 0 0;
        color: #d08a00;
      }
      /* Phones: the chat fills the screen, the history is a drawer, and the message box stays at the bottom. */
      @media (max-width: 720px) {
        .chat-shell {
          grid-template-columns: 1fr;
          height: 100%;
        }
        /* The app's navigation uses the same class name and is hidden off-screen on phones, so this overrides it. */
        .chat-shell .sidebar {
          position: fixed;
          top: 0;
          bottom: 0;
          left: 0;
          width: min(300px, 84vw);
          z-index: 40;
          transform: none;
          box-shadow: 0 0 24px rgba(0, 0, 0, 0.35);
        }
        .history-scrim {
          display: block;
          position: fixed;
          inset: 0;
          z-index: 30;
          background: rgba(0, 0, 0, 0.45);
        }
        .mobile-nav {
          display: flex;
          flex-direction: column;
          gap: 2px;
          margin-bottom: 12px;
          padding-bottom: 12px;
          border-bottom: 1px solid var(--border);
        }
        .mobile-nav a {
          color: var(--text);
          text-decoration: none;
          padding: 8px 10px;
          border-radius: 8px;
        }
        .mobile-nav a:hover {
          background: var(--hover);
        }
        .chat-header {
          padding: 0 10px;
        }
        .chat-heading {
          font-size: 0.95rem;
        }
        .model-select {
          max-width: 150px;
          font-size: 0.8rem;
        }
        .thread {
          min-height: 0;
          padding: 1rem 14px;
        }
        .composer {
          width: calc(100% - 1.5rem);
          margin-bottom: 0.5rem;
        }
        .composer-hint {
          display: none;
        }
        .footnote {
          display: none;
        }
      }
    `,
  ],
})
export class TasksComponent implements OnInit {
  private readonly api = inject(AgentApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly auth = inject(AuthStore);
  private readonly router = inject(Router);
  private readonly scope = globalThis as unknown as Record<string, unknown>;
  private readonly support = detectSpeech(this.scope);
  private readonly thread = viewChild<ElementRef<HTMLElement>>('thread');
  private recognizer: SpeechRecognitionLike | null = null;
  // True while the person is at the newest message. Then new messages scroll into view; if they scrolled up to read, they stay put.
  private followingEnd = true;

  prompt = '';
  readonly tasks = signal<TaskView[]>([]);
  readonly conversationId = signal<string>(loadConversationId());
  readonly busy = signal(false);
  // Voice mode: listen, send what was said, read the reply aloud, then listen again.
  readonly voiceMode = signal(false);
  readonly voiceState = signal<VoiceState>('idle');
  private readonly spokenTaskIds = new Set<string>();
  private readonly replyQueue: string[] = [];
  private speaking = false;
  readonly error = signal<string | null>(null);
  readonly approvals = signal<Map<string, ApprovalView>>(new Map());
  readonly heldArguments = heldArguments;
  readonly describeContext = describeContext;
  readonly contextPercent = contextPercent;
  readonly describeModelUsage = describeModelUsage;
  readonly isActive = isActive;
  // Models the person can pick. Null selection means automatic: the configured order.
  readonly models = signal<ModelView[]>([]);
  readonly available = signal<ModelView[]>([]);
  readonly selectedModel = signal<string | null>(null);
  readonly hasModels = computed(() => this.models().length + this.available().length > 0);
  // Auto mode: the agent's changes run without asking. Off by default and after every reload.
  readonly autoMode = signal(false);

  toggleAutoMode(): void {
    this.autoMode.set(!this.autoMode());
  }

  // Real machine: commands run on this computer instead of the sandbox. Off by default and after every reload.
  readonly realMachine = signal(false);

  toggleRealMachine(): void {
    this.realMachine.set(!this.realMachine());
  }

  // Models the providers offer, grouped by provider for the picker.
  readonly availableGroups = computed(() => {
    const groups = new Map<string, ModelView[]>();
    for (const model of this.available()) {
      groups.set(model.provider, [...(groups.get(model.provider) ?? []), model]);
    }
    return [...groups].map(([provider, models]) => ({ provider, models }));
  });
  // Whether the chat history sidebar is shown. The choice is remembered for this browser.
  readonly historyOpen = signal<boolean>(loadHistoryOpen());

  toggleHistory(): void {
    const next = !this.historyOpen();
    this.historyOpen.set(next);
    if (isPhone()) {
      return;
    }
    try {
      localStorage.setItem(HISTORY_KEY, next ? 'open' : 'closed');
    } catch {
      // Storage unavailable. The choice lasts until the page reloads.
    }
  }

  // Messages of the open chat, oldest first.
  readonly messages = computed(() =>
    this.tasks()
      .filter((task) => task.conversationId === this.conversationId())
      .sort((a, b) => a.createdAt.localeCompare(b.createdAt)),
  );

  // One entry per chat, newest activity first. Standalone tasks are not listed.
  readonly conversations = computed<ChatSummary[]>(() => {
    const byId = new Map<string, ChatSummary>();
    for (const task of [...this.tasks()].sort((a, b) => a.createdAt.localeCompare(b.createdAt))) {
      if (!task.conversationId) {
        continue;
      }
      const existing = byId.get(task.conversationId);
      if (!existing) {
        byId.set(task.conversationId, {
          id: task.conversationId,
          title: task.prompt.length > TITLE_LENGTH ? task.prompt.slice(0, TITLE_LENGTH) + '…' : task.prompt,
          updatedAt: task.updatedAt,
        });
      } else if (task.updatedAt > existing.updatedAt) {
        existing.updatedAt = task.updatedAt;
      }
    }
    return [...byId.values()].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt));
  });

  get canListen(): boolean {
    return this.support.recognition;
  }

  get canSpeak(): boolean {
    return this.support.synthesis;
  }

  ngOnInit(): void {
    // Leaving the page ends voice mode, so the microphone and speech stop.
    this.destroyRef.onDestroy(() => this.stopVoice());
    this.refresh();
    this.loadModels();
    // Refresh every two seconds while the page is open, so replies and approvals appear without a reload.
    interval(2000)
      .pipe(
        startWith(0),
        switchMap(() => this.api.listTasks(100)),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe({
        next: (tasks) => this.applyTasks(tasks),
        error: (err) => this.error.set(describeError(err)),
      });
  }

  onEnter(event: Event): void {
    const keyboard = event as KeyboardEvent;
    if (!keyboard.shiftKey) {
      keyboard.preventDefault();
      this.submit();
    }
  }

  submit(): void {
    const text = this.prompt.trim();
    if (text.length === 0 || this.busy()) {
      return;
    }
    // Sending a message always brings the person to the newest reply.
    this.followingEnd = true;
    this.busy.set(true);
    this.error.set(null);
    this.api.submitTask(text, crypto.randomUUID(), this.conversationId(), this.autoMode(), this.realMachine()).subscribe({
      next: () => {
        this.prompt = '';
        this.busy.set(false);
        this.refresh();
      },
      error: (err) => {
        this.busy.set(false);
        this.error.set(describeError(err));
      },
    });
  }

  // The name shown for a model id: its model name when the server knows it, otherwise the id itself.
  modelLabel(key: string): string {
    return this.models().find((model) => model.id === key)?.model
      ?? this.available().find((model) => model.id === key)?.model
      ?? key;
  }

  signOut(): void {
    this.auth.signOut();
    this.router.navigateByUrl('/login');
  }

  loadModels(): void {
    this.api.listModels().subscribe({
      next: (list) => {
        this.models.set(list.models);
        this.available.set(list.available);
        this.selectedModel.set(list.selected);
      },
      error: () => {
        // Without the list the picker stays hidden and the agent uses its automatic order.
      },
    });
  }

  chooseModel(value: string): void {
    this.error.set(null);
    this.api.selectModel(value === '' ? null : value).subscribe({
      next: (list) => this.selectedModel.set(list.selected),
      error: (err) => {
        this.error.set(describeError(err));
        this.loadModels();
      },
    });
  }

  newChat(): void {
    this.openChat(crypto.randomUUID());
  }

  openChat(id: string): void {
    this.followingEnd = true;
    if (isPhone()) {
      // Choosing a chat on a phone closes the drawer, so the chat is visible.
      this.historyOpen.set(false);
    }
    this.conversationId.set(id);
    saveConversationId(id);
    this.error.set(null);
    this.scrollToEnd();
  }

  decide(id: string, approve: boolean): void {
    this.busy.set(true);
    this.error.set(null);
    const request = approve ? this.api.approve(id) : this.api.reject(id);
    request.subscribe({
      next: (view) => {
        this.busy.set(false);
        this.approvals.update((map) => new Map(map).set(id, view));
        this.refresh();
      },
      error: (err) => {
        this.busy.set(false);
        this.error.set(describeError(err));
      },
    });
  }

  approvalIdsOf(text: string | null): string[] {
    if (!text || !text.includes('pproval')) {
      return [];
    }
    return [...new Set(text.match(APPROVAL_ID) ?? [])];
  }

  label(target: string): string {
    return TARGET_LABELS[target] ?? target;
  }

  voiceLabel(): string {
    switch (this.voiceState()) {
      case 'listening':
        return 'Listening… speak now';
      case 'thinking':
        return 'Thinking…';
      case 'speaking':
        return 'Speaking…';
      default:
        return 'Voice mode is on';
    }
  }

  toggleVoice(): void {
    if (this.voiceMode()) {
      this.stopVoice();
      return;
    }
    if (!this.canListen) {
      this.error.set('Voice input is not available in this browser.');
      return;
    }
    this.startVoice();
  }

  stopVoice(): void {
    this.voiceMode.set(false);
    this.voiceState.set('idle');
    this.replyQueue.length = 0;
    this.speaking = false;
    this.recognizer?.stop();
    this.recognizer = null;
    cancelSpeech(this.scope);
    this.currentAudio?.pause();
    this.currentAudio = null;
  }

  private startVoice(): void {
    this.error.set(null);
    // Replies that already exist are not read out. Only replies that arrive from now on are spoken.
    for (const task of this.tasks()) {
      if (task.status === 'Done' || task.status === 'Failed') {
        this.spokenTaskIds.add(task.id);
      }
    }
    this.voiceMode.set(true);
    this.listenOnce();
  }

  private listenOnce(): void {
    if (!this.voiceMode()) {
      return;
    }
    // Only one recognizer may run at a time. A second one would fight the first and drop what the person says.
    if (this.recognizer) {
      return;
    }
    const recognizer = createRecognizer(this.scope);
    if (!recognizer) {
      this.error.set('Voice input is not available in this browser.');
      this.stopVoice();
      return;
    }
    this.recognizer = recognizer;
    this.voiceState.set('listening');

    let heard = false;
    recognizer.onresult = (event) => {
      const results = event.results;
      const text = results.length > 0 ? results[results.length - 1][0].transcript.trim() : '';
      if (text.length > 0) {
        heard = true;
        this.recognizer = null;
        this.sendVoice(text);
      }
    };
    recognizer.onerror = (event) => {
      // A silent turn is normal. Anything else stops voice mode and says why, so it does not loop on an error.
      if (event.error === 'no-speech' || event.error === 'aborted') {
        return;
      }
      this.error.set(
        event.error === 'not-allowed' || event.error === 'service-not-allowed'
          ? 'Microphone permission was denied.'
          : 'Voice input failed. Type the message instead.',
      );
      this.stopVoice();
    };
    recognizer.onend = () => {
      // The browser stops after a pause. Listen again unless a message was heard, voice mode ended,
      // or this recognizer was already replaced by a newer one.
      if (this.recognizer !== recognizer) {
        return;
      }
      if (!heard && this.voiceMode() && this.voiceState() === 'listening') {
        setTimeout(() => this.listenOnce(), 250);
      }
    };
    recognizer.start();
  }

  private sendVoice(text: string): void {
    this.followingEnd = true;
    this.voiceState.set('thinking');
    this.api.submitTask(text, crypto.randomUUID(), this.conversationId(), this.autoMode(), this.realMachine()).subscribe({
      next: () => this.refresh(),
      error: (err) => {
        this.error.set(describeError(err));
        this.replyQueue.push('Sorry, I could not send that.');
        this.processReplies();
      },
    });
  }

  // Queues the replies that finished since the last poll, so each one is read exactly once.
  private queueNewReplies(): void {
    if (!this.voiceMode()) {
      return;
    }
    let queued = 0;
    for (const task of this.messages()) {
      if (this.spokenTaskIds.has(task.id) || (task.status !== 'Done' && task.status !== 'Failed')) {
        continue;
      }
      this.spokenTaskIds.add(task.id);
      this.replyQueue.push(this.spokenText(task));
      queued++;
    }
    // Only a new reply starts speaking. A poll with nothing new must not restart listening.
    if (queued > 0) {
      this.processReplies();
    }
  }

  private processReplies(): void {
    if (!this.voiceMode() || this.speaking) {
      return;
    }
    const next = this.replyQueue.shift();
    if (next === undefined) {
      // Back to listening, unless a reply to the person's own message is still on its way, or a recognizer is running.
      if (this.voiceState() !== 'thinking' && this.recognizer === null) {
        this.listenOnce();
      }
      return;
    }
    this.speaking = true;
    this.recognizer?.stop();
    this.recognizer = null;
    this.voiceState.set('speaking');
    this.speakReply(next).then((spoke) => {
      this.speaking = false;
      if (!spoke) {
        this.error.set('Read-aloud is not available in this browser.');
      }
      this.processReplies();
    });
  }

  // What the agent says aloud: the reply without markdown symbols or approval lines.
  private spokenText(task: TaskView): string {
    if (task.status === 'Failed') {
      return 'That did not work.';
    }
    const visible = (task.result ?? '')
      .split('\n')
      .filter((line) => !/waiting for approval|is waiting for a person/i.test(line))
      .join(' ')
      .replace(/```[\s\S]*?```/g, ' code block ')
      .replace(/[*_`#>\[\]()|]/g, '')
      .replace(/\s+/g, ' ')
      .trim();
    if (visible.length === 0) {
      return this.approvalIdsOf(task.result).length > 0
        ? 'This needs your approval. Check the card on the screen.'
        : 'Done.';
    }
    return visible.length > MAX_SPOKEN_CHARACTERS ? visible.slice(0, MAX_SPOKEN_CHARACTERS) + '. The rest is on the screen.' : visible;
  }

  currentTitle(): string {
    const chat = this.conversations().find((item) => item.id === this.conversationId());
    return chat ? chat.title : 'New chat';
  }

  // The agent posts a follow-up after an approved change. It is a system note, not something the person typed.
  isSystemNote(prompt: string): boolean {
    return prompt.startsWith('The change you proposed with the tool');
  }

  render(text: string | null): string {
    if (!text) {
      return '';
    }
    // Approval cards show the waiting state, so the raw "Waiting for approval" lines are left out of the reply.
    const visible = text
      .split('\n')
      .filter((line) => !/waiting for approval|is waiting for a person/i.test(line))
      .join('\n')
      .trim();
    return renderMarkdown(visible);
  }

  read(text: string | null): void {
    if (text === null) {
      return;
    }
    this.speakReply(text).then((spoke) => {
      if (!spoke) {
        this.error.set('Read-aloud is not available in this browser.');
      }
    });
  }

  private currentAudio: HTMLAudioElement | null = null;

  /** Plays the reply with the Google voice. Resolves false when that is not possible, so the browser voice is used. */
  private speakWithGoogle(text: string): Promise<boolean> {
    return new Promise((resolve) => {
      this.api.speech(text).subscribe({
        next: (blob) => {
          const url = URL.createObjectURL(blob);
          const audio = new Audio(url);
          this.currentAudio = audio;
          audio.onended = () => {
            URL.revokeObjectURL(url);
            this.currentAudio = null;
            resolve(true);
          };
          audio.onerror = () => {
            URL.revokeObjectURL(url);
            this.currentAudio = null;
            resolve(false);
          };
          audio.play().catch(() => resolve(false));
        },
        error: () => resolve(false),
      });
    });
  }

  /** The Google voice when it works, otherwise the browser's own voice. Resolves once the speech has ended. */
  private async speakReply(text: string): Promise<boolean> {
    if (await this.speakWithGoogle(text)) {
      return true;
    }
    return speakAndWait(text, this.scope);
  }

  private refresh(): void {
    this.api.listTasks(100).subscribe({
      next: (tasks) => this.applyTasks(tasks),
      error: (err) => this.error.set(describeError(err)),
    });
  }

  private applyTasks(tasks: TaskView[]): void {
    // A task that just finished used tokens, so the picker's usage for today is out of date.
    const wasActive = new Set(this.tasks().filter((task) => isActive(task)).map((task) => task.id));
    if (tasks.some((task) => wasActive.has(task.id) && !isActive(task))) {
      this.loadModels();
    }
    this.tasks.set(tasks);
    this.loadApprovals(tasks);
    this.queueNewReplies();
    this.scrollToEnd();
  }

  // Fetch each approval a reply mentions. Pending ones are refreshed so their buttons change once decided.
  private loadApprovals(tasks: TaskView[]): void {
    const ids = new Set(tasks.flatMap((task) => this.approvalIdsOf(task.result)));
    for (const id of ids) {
      const known = this.approvals().get(id);
      if (known && known.status !== 'Pending') {
        continue;
      }
      this.api.getApproval(id).subscribe({
        next: (view) => this.approvals.update((map) => new Map(map).set(id, view)),
        error: () => {
          // A missing approval shows no card, so the rest of the page still works.
        },
      });
    }
  }

  onThreadScroll(): void {
    const element = this.thread()?.nativeElement;
    if (element) {
      this.followingEnd = element.scrollHeight - element.scrollTop - element.clientHeight < 80;
    }
  }

  private scrollToEnd(force = false): void {
    if (!force && !this.followingEnd) {
      return;
    }
    setTimeout(() => {
      const element = this.thread()?.nativeElement;
      if (element) {
        element.scrollTop = element.scrollHeight;
      }
    });
  }
}
