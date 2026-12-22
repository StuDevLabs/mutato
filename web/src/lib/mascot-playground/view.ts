// What the mascot playground shows, and its two written forms: the link that brings the exact view
// back, and the feedback pasted to whoever changes the mascot next. No DOM or three.js in here, so
// node can test it.

import { HOME_CAMERA } from '../mascot-hero/camera.ts';
import { MUTATIONS, type Look } from '../mascot-hero/mutations.ts';

export type Vec3 = readonly [number, number, number];

/** A numbered note stuck to a spot on the model. */
export interface Pin {
  /** The mesh it is on, by its Blender name. */
  part: string;
  /** Where, and which way the surface faces there, in the mesh's own space. */
  at: Vec3;
  normal: Vec3;
  text: string;
}

export interface View {
  /** How far into each look the potato is, 0 to 1. Looks at 0 are left out. */
  looks: Partial<Record<Look, number>>;
  camera: { position: Vec3; target: Vec3 };
  /** The mascot's clock, in seconds: it alone drives the rock, the blinks and everything else that moves. */
  time: number;
  playing: boolean;
  /** Where it looks and turns to: across and up, -1 to 1 from edge to edge of the canvas. */
  gaze: readonly [number, number];
  theme?: 'light' | 'dark';
  pins: Pin[];
  note: string;
}

export const GAZE_MAX = 1.3;

export const homeView = (): View => ({
  looks: {},
  camera: { position: HOME_CAMERA.position, target: HOME_CAMERA.target },
  time: 0,
  playing: false,
  gaze: [0, 0],
  pins: [],
  note: '',
});

// ---- the link

const round = (n: number, places = 3) => Number(n.toFixed(places)) + 0;
const list = (numbers: readonly number[]) => numbers.map((n) => round(n)).join(',');

/** The view as a URL hash, without the `#`: readable, so a look or an angle can be edited by hand. */
export function encodeView(view: View): string {
  const params = new URLSearchParams();
  const looks = Object.entries(view.looks).map(([look, t]) => (t === 1 ? look : `${look}:${round(t)}`));
  if (looks.length) params.set('looks', looks.join(','));
  params.set('cam', list([...view.camera.position, ...view.camera.target]));
  params.set('t', String(round(view.time)));
  if (view.playing) params.set('play', '1');
  if (view.gaze.some((n) => n)) params.set('gaze', list(view.gaze));
  if (view.theme) params.set('theme', view.theme);
  for (const pin of view.pins) params.append('pin', [pin.part, list(pin.at), list(pin.normal), pin.text].join('~'));
  if (view.note) params.set('note', view.note);
  // Legal in a fragment as they are, and far easier to read.
  return params.toString().replaceAll('%2C', ',').replaceAll('%3A', ':').replaceAll('%7E', '~');
}

/** `count` finite numbers from "1,2,3", or null. */
function numbers(text: string | null | undefined, count: number): number[] | null {
  const found = (text ?? '').split(',').map((n) => (n.trim() ? Number(n) : NaN));
  return found.length === count && found.every(Number.isFinite) ? found : null;
}

const clamp = (n: number, low: number, high: number) => Math.min(high, Math.max(low, n));
const isLook = (name: string): name is Look => MUTATIONS.some((m) => m.look === name);

/** Reads a link's hash. Whatever is missing or makes no sense is as on the homepage. */
export function decodeView(hash: string): View {
  const params = new URLSearchParams(hash.replace(/^#/, ''));
  const view = homeView();
  for (const entry of (params.get('looks') ?? '').split(',')) {
    const [look, amount = '1'] = entry.split(':');
    const t = clamp(Number(amount), 0, 1);
    if (isLook(look) && t > 0) view.looks[look] = t;
  }
  const cam = numbers(params.get('cam'), 6);
  if (cam) {
    const [x, y, z, tx, ty, tz] = cam;
    if (Math.hypot(x - tx, y - ty, z - tz) > 0.01) view.camera = { position: [x, y, z], target: [tx, ty, tz] };
  }
  view.time = Math.max(0, numbers(params.get('t'), 1)?.[0] ?? 0);
  view.playing = params.get('play') === '1';
  const gaze = numbers(params.get('gaze'), 2);
  if (gaze) view.gaze = [clamp(gaze[0], -GAZE_MAX, GAZE_MAX), clamp(gaze[1], -GAZE_MAX, GAZE_MAX)];
  const theme = params.get('theme');
  if (theme === 'light' || theme === 'dark') view.theme = theme;
  for (const text of params.getAll('pin')) {
    const [part, at, normal, ...rest] = text.split('~');
    const p = numbers(at, 3);
    const n = numbers(normal, 3);
    if (part && p && n) view.pins.push({ part, at: [p[0], p[1], p[2]], normal: [n[0], n[1], n[2]], text: rest.join('~') });
  }
  view.note = params.get('note') ?? '';
  return view;
}

// ---- the camera in words

export interface Orbit {
  /** Degrees round from the front, -180 to 180: positive once the camera has moved to the viewer's right. */
  around: number;
  /** Degrees above the target, -90 to 90. */
  above: number;
  distance: number;
}

const DEGREES = 180 / Math.PI;

export function toOrbit({ position, target }: View['camera']): Orbit {
  const [x, y, z] = position.map((n, i) => n - target[i]);
  const distance = Math.hypot(x, y, z);
  return { around: Math.atan2(x, z) * DEGREES, above: Math.asin(y / distance) * DEGREES, distance };
}

export function fromOrbit({ around, above, distance }: Orbit, target: Vec3): View['camera'] {
  const flat = Math.cos(above / DEGREES) * distance;
  return {
    position: [
      target[0] + Math.sin(around / DEGREES) * flat,
      target[1] + Math.sin(above / DEGREES) * distance,
      target[2] + Math.cos(around / DEGREES) * flat,
    ],
    target,
  };
}

export const HOME_ORBIT = toOrbit(HOME_CAMERA);

/** Whether this is the homepage's own camera, near enough. */
export const isHome = (camera: View['camera']) =>
  [...camera.position, ...camera.target].every((n, i) => Math.abs(n - [...HOME_CAMERA.position, ...HOME_CAMERA.target][i]) < 0.01);

export function describeCamera(camera: View['camera']): string {
  if (isHome(camera)) return 'as on the homepage';
  const { around, above, distance } = toOrbit(camera);
  const zoom = HOME_ORBIT.distance / distance;
  const words = [];
  if (Math.abs(around) >= 175) words.push('from behind');
  else if (Math.abs(around) < 1) words.push('from the front');
  else words.push(`${Math.round(Math.abs(around))}° round to the viewer’s ${around > 0 ? 'right' : 'left'}`);
  // The homepage's own camera sits a hair above its target.
  const lift = Math.round(above - HOME_ORBIT.above);
  if (lift) words.push(`${Math.abs(lift)}° ${lift > 0 ? 'higher' : 'lower'}`);
  if (Math.abs(zoom - 1) >= 0.05) words.push(zoom > 1 ? `${zoom.toFixed(1)}× closer` : `${(1 / zoom).toFixed(1)}× further away`);
  if (camera.target.some((n, i) => Math.abs(n - HOME_CAMERA.target[i]) > 0.05)) words.push('off centre');
  return words.join(', ');
}

// ---- the feedback

/** What the page adds about a pin at the moment of copying. */
export interface PinSighting {
  material: string;
  /** Where it is in the scene: x to the viewer's right, y up, z towards the homepage's camera. */
  inScene: Vec3;
  /** Where it is in the picture, as fractions from the top left. */
  inPicture: readonly [number, number];
  /** Whether it is on the side facing the camera. */
  facing: boolean;
}

/** Where the view was seen, for telling a bug in the mascot from one of a browser or a screen. */
export interface Surroundings {
  build: string;
  stage: { size: number; pixelRatio: number };
  browser: string;
  /** One for each pin: null if its part is not showing. */
  sightings: (PinSighting | null)[];
}

export function describe(view: View, { build, stage, browser, sightings }: Surroundings) {
  const { around, above, distance } = toOrbit(view.camera);
  const vector = (v: Vec3) => v.map((n) => round(n));
  return {
    note: view.note,
    pins: view.pins.map((pin, i) => ({
      number: i + 1,
      text: pin.text,
      part: pin.part,
      ...sightings[i],
      at: vector(pin.at),
      normal: vector(pin.normal),
    })),
    looks: view.looks,
    time: round(view.time),
    gaze: view.gaze,
    camera: {
      seen: describeCamera(view.camera),
      around: round(around, 1),
      above: round(above, 1),
      distance: round(distance, 2),
      position: vector(view.camera.position),
      target: vector(view.camera.target),
      fov: HOME_CAMERA.fov,
    },
    theme: view.theme,
    stage,
    build,
    browser,
  };
}

/** The feedback as pasted: it says how to get the view back, for a reader who has never seen the page. */
export function writeFeedback(link: string, feedback: ReturnType<typeof describe>): string {
  // Lists of numbers go on one line. Only the layout has bare line breaks, so no text is touched.
  const json = JSON.stringify(feedback, null, 2).replace(/\[\n([^[\]{}"]*)\n\s*\]/g, (_, items: string) => `[${items.trim().replace(/\s*\n\s*/g, ' ')}]`);
  return `Mascot feedback: ${feedback.note || (feedback.pins.length ? 'see the pins' : '(no note)')}

Same view: ${link}
Render it from web/ with \`npm run mascot-shot -- '<that link>'\` (web/README.md, "Mascot playground").

\`\`\`json
${json}
\`\`\`
`;
}
