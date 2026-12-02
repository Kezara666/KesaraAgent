import { base64ToBytes, bytesToBase64, floatToInt16, INPUT_RATE, int16ToFloat, OUTPUT_RATE, resample } from './pcm';

export type LiveState = 'idle' | 'connecting' | 'listening' | 'thinking' | 'speaking' | 'error';

export type LiveEvent =
  | { type: 'state'; state: LiveState }
  | { type: 'transcript'; role: 'user' | 'model'; text: string }
  | { type: 'tool'; name: string; output: string }
  | { type: 'error'; message: string };

// Captures microphone audio in an AudioWorklet and hands it to the main thread in chunks.
const CAPTURE_WORKLET = `
class CaptureProcessor extends AudioWorkletProcessor {
  process(inputs) {
    const channel = inputs[0] && inputs[0][0];
    if (channel) this.port.postMessage(channel.slice(0));
    return true;
  }
}
registerProcessor('capture', CaptureProcessor);
`;

// About 200 ms of 16 kHz audio per message keeps the connection busy without flooding it.
const SEND_SAMPLES = 3200;

/**
 * A live voice conversation with the agent. The browser sends microphone audio to the API, which relays it to Gemini Live.
 * Replies come back as audio and are played as they arrive. Tool results and transcripts are reported to the page.
 */
export class LiveVoice {
  private socket: WebSocket | null = null;
  private stream: MediaStream | null = null;
  private captureContext: AudioContext | null = null;
  private playbackContext: AudioContext | null = null;
  private worklet: AudioWorkletNode | null = null;
  private pending: Float32Array[] = [];
  private pendingLength = 0;
  private playbackTime = 0;
  private playing: AudioBufferSourceNode[] = [];

  constructor(private readonly onEvent: (event: LiveEvent) => void) {}

  async start(token: string): Promise<void> {
    if (this.socket) {
      return;
    }
    this.onEvent({ type: 'state', state: 'connecting' });

    const scheme = location.protocol === 'https:' ? 'wss' : 'ws';
    const url = `${scheme}://${location.host}/api/v1/voice/live?token=${encodeURIComponent(token)}`;
    const socket = new WebSocket(url);
    this.socket = socket;

    socket.onmessage = (event) => this.handleServerMessage(event.data);
    socket.onclose = () => this.stop();
    socket.onerror = () => {
      this.onEvent({ type: 'error', message: 'The live voice connection failed.' });
      this.stop();
    };

    await new Promise<void>((resolve, reject) => {
      socket.onopen = () => resolve();
      socket.addEventListener('close', () => reject(new Error('closed')), { once: true });
    });

    try {
      await this.startMicrophone();
    } catch {
      this.onEvent({ type: 'error', message: 'Microphone access was denied or is not available.' });
      this.stop();
    }
  }

  stop(): void {
    if (this.socket && this.socket.readyState === WebSocket.OPEN) {
      this.socket.send(JSON.stringify({ type: 'end' }));
    }
    this.socket?.close();
    this.socket = null;
    this.stream?.getTracks().forEach((track) => track.stop());
    this.stream = null;
    this.worklet?.disconnect();
    this.worklet = null;
    void this.captureContext?.close();
    this.captureContext = null;
    this.clearPlayback();
    void this.playbackContext?.close();
    this.playbackContext = null;
    this.pending = [];
    this.pendingLength = 0;
    this.onEvent({ type: 'state', state: 'idle' });
  }

  private async startMicrophone(): Promise<void> {
    // Echo cancellation keeps the agent's own voice from being heard as speech and cutting itself off.
    this.stream = await navigator.mediaDevices.getUserMedia({
      audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true },
    });
    this.captureContext = new AudioContext();
    const blob = new Blob([CAPTURE_WORKLET], { type: 'application/javascript' });
    await this.captureContext.audioWorklet.addModule(URL.createObjectURL(blob));

    const source = this.captureContext.createMediaStreamSource(this.stream);
    this.worklet = new AudioWorkletNode(this.captureContext, 'capture');
    this.worklet.port.onmessage = (event: MessageEvent<Float32Array>) => this.handleMicrophone(event.data);
    source.connect(this.worklet);

    this.playbackContext = new AudioContext({ sampleRate: OUTPUT_RATE });
    this.onEvent({ type: 'state', state: 'listening' });
  }

  private handleMicrophone(chunk: Float32Array): void {
    if (this.socket?.readyState !== WebSocket.OPEN || !this.captureContext) {
      return;
    }
    const resampled = resample(chunk, this.captureContext.sampleRate, INPUT_RATE);
    this.pending.push(resampled);
    this.pendingLength += resampled.length;
    if (this.pendingLength < SEND_SAMPLES) {
      return;
    }

    const merged = new Float32Array(this.pendingLength);
    let offset = 0;
    for (const part of this.pending) {
      merged.set(part, offset);
      offset += part.length;
    }
    this.pending = [];
    this.pendingLength = 0;

    const pcm = floatToInt16(merged);
    this.socket.send(JSON.stringify({ type: 'audio', data: bytesToBase64(new Uint8Array(pcm.buffer)) }));
  }

  private handleServerMessage(raw: unknown): void {
    if (typeof raw !== 'string') {
      return;
    }
    const message = JSON.parse(raw) as {
      type: string;
      data?: string;
      role?: 'user' | 'model';
      text?: string;
      name?: string;
      output?: string;
      message?: string;
    };

    switch (message.type) {
      case 'ready':
        this.onEvent({ type: 'state', state: 'listening' });
        break;
      case 'audio':
        this.playAudio(message.data ?? '');
        this.onEvent({ type: 'state', state: 'speaking' });
        break;
      case 'interrupted':
        this.clearPlayback();
        this.onEvent({ type: 'state', state: 'listening' });
        break;
      case 'turnComplete':
        this.onEvent({ type: 'state', state: 'listening' });
        break;
      case 'transcript':
        if (message.role && message.text) {
          this.onEvent({ type: 'transcript', role: message.role, text: message.text });
        }
        break;
      case 'tool':
        this.onEvent({ type: 'tool', name: message.name ?? '', output: message.output ?? '' });
        this.onEvent({ type: 'state', state: 'thinking' });
        break;
      case 'error':
        this.onEvent({ type: 'error', message: message.message ?? 'The live voice session stopped.' });
        this.stop();
        break;
    }
  }

  private playAudio(encoded: string): void {
    if (!this.playbackContext || !encoded) {
      return;
    }
    const pcm = new Int16Array(base64ToBytes(encoded).buffer);
    const samples = int16ToFloat(pcm);
    const buffer = this.playbackContext.createBuffer(1, samples.length, OUTPUT_RATE);
    buffer.copyToChannel(samples as Float32Array<ArrayBuffer>, 0);

    const source = this.playbackContext.createBufferSource();
    source.buffer = buffer;
    source.connect(this.playbackContext.destination);

    // Chunks are queued back to back, so the speech does not stutter.
    const startAt = Math.max(this.playbackContext.currentTime, this.playbackTime);
    source.start(startAt);
    this.playbackTime = startAt + buffer.duration;
    this.playing.push(source);
    source.onended = () => {
      this.playing = this.playing.filter((item) => item !== source);
    };
  }

  private clearPlayback(): void {
    for (const source of this.playing) {
      try {
        source.stop();
      } catch {
        // Already finished.
      }
    }
    this.playing = [];
    this.playbackTime = 0;
  }
}
