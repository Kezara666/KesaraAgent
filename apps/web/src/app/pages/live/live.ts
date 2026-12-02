import { Component, DestroyRef, inject, signal } from '@angular/core';
import { AuthStore } from '../../core/auth';
import { LiveEvent, LiveState, LiveVoice } from '../../core/live-voice';

interface Line {
  role: 'you' | 'agent' | 'tool';
  text: string;
}

const STATE_TEXT: Record<LiveState, string> = {
  idle: 'Tap to start talking',
  connecting: 'Connecting…',
  listening: 'Listening… speak now',
  thinking: 'Working…',
  speaking: 'Speaking…',
  error: 'Stopped',
};

@Component({
  selector: 'app-live',
  template: `
    <section class="live">
      <header class="live-header">
        <h1>Live voice</h1>
        <span class="muted small">Talk to the agent. It answers out loud. It can read and search your workspace; changes still need approval in the chat.</span>
      </header>

      <div class="orb-wrap">
        <button
          type="button"
          class="orb"
          [class]="'orb ' + state()"
          (click)="toggle()"
          [attr.aria-label]="active() ? 'End live voice' : 'Start live voice'"
        ></button>
        <p class="status" role="status" aria-live="polite">{{ statusText() }}</p>
        @if (active()) {
          <button type="button" class="secondary" (click)="toggle()">End conversation</button>
        }
        @if (error()) {
          <p class="error" role="alert">{{ error() }}</p>
        }
      </div>

      <div class="transcript" aria-label="Conversation">
        @for (line of lines(); track $index) {
          <p class="line" [class]="'line ' + line.role">
            <strong>{{ label(line.role) }}</strong> {{ line.text }}
          </p>
        } @empty {
          <p class="muted">The conversation appears here.</p>
        }
      </div>
    </section>
  `,
  styles: [
    `
      .live {
        max-width: 760px;
        margin: 0 auto;
        padding: 16px;
        display: flex;
        flex-direction: column;
        gap: 16px;
      }
      .live-header h1 {
        margin: 0 0 4px;
      }
      .small {
        font-size: 0.85rem;
      }
      .orb-wrap {
        display: flex;
        flex-direction: column;
        align-items: center;
        gap: 12px;
        padding: 24px 0;
      }
      .orb {
        width: 132px;
        height: 132px;
        border-radius: 50%;
        border: none;
        margin: 0;
        padding: 0;
        background: radial-gradient(circle at 35% 35%, #f0a58a, var(--accent));
        cursor: pointer;
        box-shadow: 0 0 0 0 rgba(217, 119, 87, 0.4);
      }
      .orb.listening {
        animation: pulse 1.6s ease-in-out infinite;
      }
      .orb.speaking {
        background: radial-gradient(circle at 35% 35%, #b5d4ff, #6ea8fe);
        animation: pulse 0.9s ease-in-out infinite;
      }
      .orb.thinking,
      .orb.connecting {
        background: radial-gradient(circle at 35% 35%, #c9c7bf, var(--muted));
        animation: pulse 2.4s ease-in-out infinite;
      }
      .status {
        margin: 0;
        font-size: 1rem;
      }
      .transcript {
        display: flex;
        flex-direction: column;
        gap: 10px;
      }
      .line {
        margin: 0;
        padding: 10px 12px;
        border-radius: 12px;
        background: var(--panel);
      }
      .line.you {
        align-self: flex-end;
        background: var(--user-bubble);
      }
      .line.tool {
        font-size: 0.85rem;
        color: var(--muted);
      }
      @keyframes pulse {
        0%,
        100% {
          transform: scale(0.94);
        }
        50% {
          transform: scale(1.06);
        }
      }
      @media (prefers-reduced-motion: reduce) {
        .orb {
          animation: none !important;
        }
      }
    `,
  ],
})
export class LiveComponent {
  private readonly auth = inject(AuthStore);
  private readonly destroyRef = inject(DestroyRef);

  readonly state = signal<LiveState>('idle');
  readonly active = signal(false);
  readonly error = signal<string | null>(null);
  readonly lines = signal<Line[]>([]);
  readonly statusText = () => STATE_TEXT[this.state()];

  private readonly voice = new LiveVoice((event) => this.handle(event));

  constructor() {
    this.destroyRef.onDestroy(() => this.voice.stop());
  }

  toggle(): void {
    if (this.active()) {
      this.voice.stop();
      this.active.set(false);
      return;
    }
    const token = this.auth.token();
    if (!token) {
      this.error.set('Sign in first.');
      return;
    }
    this.error.set(null);
    this.active.set(true);
    this.voice.start(token).catch(() => {
      this.active.set(false);
      this.error.set('Could not start live voice.');
    });
  }

  label(role: Line['role']): string {
    return role === 'you' ? 'You' : role === 'agent' ? 'Agent' : 'Tool';
  }

  private handle(event: LiveEvent): void {
    switch (event.type) {
      case 'state':
        this.state.set(event.state);
        if (event.state === 'idle') {
          this.active.set(false);
        }
        break;
      case 'transcript':
        this.appendTranscript(event.role === 'user' ? 'you' : 'agent', event.text);
        break;
      case 'tool':
        this.lines.update((items) => [...items, { role: 'tool', text: `${event.name}: ${event.output.slice(0, 200)}` }]);
        break;
      case 'error':
        this.error.set(event.message);
        this.active.set(false);
        break;
    }
  }

  // Transcripts arrive in small pieces, so consecutive pieces from the same speaker are joined into one line.
  private appendTranscript(role: 'you' | 'agent', text: string): void {
    this.lines.update((items) => {
      const last = items[items.length - 1];
      if (last && last.role === role) {
        return [...items.slice(0, -1), { role, text: last.text + text }];
      }
      return [...items, { role, text: text.trimStart() }];
    });
  }
}
