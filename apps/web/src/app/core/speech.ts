/** Minimal, feature-detected wrapper around the browser speech APIs. Audio is handled by the browser, not sent to the agent. */

export interface SpeechSupport {
  recognition: boolean;
  synthesis: boolean;
}

export interface SpeechRecognitionLike {
  lang: string;
  interimResults: boolean;
  continuous: boolean;
  onresult: ((event: { results: ArrayLike<ArrayLike<{ transcript: string }>> }) => void) | null;
  onerror: ((event: { error: string }) => void) | null;
  onend: (() => void) | null;
  start(): void;
  stop(): void;
}

type RecognitionConstructor = new () => SpeechRecognitionLike;

interface UtteranceLike {
  onend: (() => void) | null;
  onerror: (() => void) | null;
}

export function detectSpeech(scope: Record<string, unknown>): SpeechSupport {
  const recognition = (scope['SpeechRecognition'] ?? scope['webkitSpeechRecognition']) !== undefined;
  const synthesis = scope['speechSynthesis'] !== undefined && scope['SpeechSynthesisUtterance'] !== undefined;
  return { recognition, synthesis };
}

/** Builds a recognizer for one utterance, or returns null when the browser has no speech recognition. */
export function createRecognizer(scope: Record<string, unknown>, lang = 'en-US'): SpeechRecognitionLike | null {
  const constructor = (scope['SpeechRecognition'] ?? scope['webkitSpeechRecognition']) as RecognitionConstructor | undefined;
  if (!constructor) {
    return null;
  }
  const recognizer = new constructor();
  recognizer.lang = lang;
  recognizer.interimResults = false;
  recognizer.continuous = false;
  return recognizer;
}

/** Reads text aloud when the browser supports it. Returns false when it cannot. */
export function speak(text: string, scope: Record<string, unknown>): boolean {
  const synth = scope['speechSynthesis'] as { speak(utterance: unknown): void } | undefined;
  const UtteranceConstructor = scope['SpeechSynthesisUtterance'] as (new (text: string) => unknown) | undefined;
  if (!synth || !UtteranceConstructor) {
    return false;
  }
  synth.speak(new UtteranceConstructor(text));
  return true;
}

/**
 * Reads text aloud and resolves when the speech ends or fails. Resolves false when the browser cannot speak.
 * Used by voice mode, which must wait for one reply to finish before listening again.
 */
export function speakAndWait(text: string, scope: Record<string, unknown>): Promise<boolean> {
  const synth = scope['speechSynthesis'] as { speak(utterance: unknown): void } | undefined;
  const UtteranceConstructor = scope['SpeechSynthesisUtterance'] as (new (text: string) => UtteranceLike) | undefined;
  if (!synth || !UtteranceConstructor) {
    return Promise.resolve(false);
  }
  return new Promise<boolean>((resolve) => {
    // Some browsers never fire "end" for long text. A generous timeout keeps voice mode from stalling.
    const fallback = setTimeout(() => resolve(true), 15_000 + text.length * 150);
    const done = () => {
      clearTimeout(fallback);
      resolve(true);
    };
    const utterance = new UtteranceConstructor(text);
    utterance.onend = done;
    utterance.onerror = done;
    synth.speak(utterance);
  });
}

/** Stops any speech in progress. Does nothing when the browser cannot speak. */
export function cancelSpeech(scope: Record<string, unknown>): void {
  const synth = scope['speechSynthesis'] as { cancel(): void } | undefined;
  synth?.cancel();
}
