import { describe, expect, it } from 'vitest';
import { base64ToBytes, bytesToBase64, floatToInt16, int16ToFloat, resample } from './pcm';

describe('pcm helpers', () => {
  it('converts float samples to 16-bit PCM and back without losing the sign', () => {
    const pcm = floatToInt16(new Float32Array([0, 1, -1, 0.5]));

    expect(Array.from(pcm)).toEqual([0, 32767, -32768, 16383]);
    const back = int16ToFloat(pcm);
    expect(back[1]).toBeCloseTo(1, 3);
    expect(back[2]).toBeCloseTo(-1, 3);
  });

  it('clamps samples outside the -1..1 range', () => {
    expect(Array.from(floatToInt16(new Float32Array([2, -3])))).toEqual([32767, -32768]);
  });

  it('resamples 48 kHz to 16 kHz with one third of the samples', () => {
    const input = new Float32Array(4800).fill(0.25);

    const output = resample(input, 48000, 16000);

    expect(output.length).toBe(1600);
    expect(output[10]).toBeCloseTo(0.25, 5);
  });

  it('leaves audio alone when the rates already match', () => {
    const input = new Float32Array([0.1, 0.2]);
    expect(resample(input, 16000, 16000)).toBe(input);
  });

  it('round-trips bytes through base64', () => {
    const bytes = new Uint8Array([0, 1, 2, 250, 255]);
    expect(Array.from(base64ToBytes(bytesToBase64(bytes)))).toEqual([0, 1, 2, 250, 255]);
  });
});
