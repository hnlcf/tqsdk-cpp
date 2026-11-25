export type FeedbackKind = "click" | "success" | "error";

export interface FeedbackNote {
  frequency: number;
  offset: number;
  duration: number;
  gain: number;
  type: OscillatorType;
}

/**
 * Short synthesized cues; no audio asset is bundled and no network request is
 * made. The click cue is intentionally quieter than the result cues.
 */
export function feedbackPattern(kind: FeedbackKind): FeedbackNote[] {
  switch (kind) {
    case "success":
      return [
        { frequency: 880, offset: 0, duration: 0.07, gain: 0.05, type: "sine" },
        { frequency: 1318.5, offset: 0.09, duration: 0.11, gain: 0.055, type: "sine" },
      ];
    case "error":
      return [
        { frequency: 246.9, offset: 0, duration: 0.12, gain: 0.06, type: "triangle" },
        { frequency: 185, offset: 0.14, duration: 0.18, gain: 0.06, type: "triangle" },
      ];
    default:
      return [{ frequency: 1046.5, offset: 0, duration: 0.04, gain: 0.025, type: "sine" }];
  }
}

let audioContext: AudioContext | undefined;

function getAudioContext(): AudioContext | undefined {
  if (typeof window === "undefined") return undefined;
  if (audioContext) return audioContext;
  const ctor =
    window.AudioContext ??
    (window as typeof window & { webkitAudioContext?: typeof AudioContext }).webkitAudioContext;
  if (!ctor) return undefined;
  try {
    audioContext = new ctor();
  } catch {
    return undefined;
  }
  return audioContext;
}

/** Must be called from a user gesture the first time (order button/keyboard). */
export function playFeedbackSound(kind: FeedbackKind): void {
  const context = getAudioContext();
  if (!context) return;
  if (context.state === "suspended") void context.resume();
  const base = context.currentTime;
  for (const note of feedbackPattern(kind)) {
    const start = base + note.offset;
    const end = start + note.duration;
    const oscillator = context.createOscillator();
    const gain = context.createGain();
    oscillator.type = note.type;
    oscillator.frequency.setValueAtTime(note.frequency, start);
    gain.gain.setValueAtTime(0.0001, start);
    gain.gain.exponentialRampToValueAtTime(note.gain, start + 0.008);
    gain.gain.exponentialRampToValueAtTime(0.0001, end);
    oscillator.connect(gain);
    gain.connect(context.destination);
    oscillator.start(start);
    oscillator.stop(end + 0.01);
  }
}
