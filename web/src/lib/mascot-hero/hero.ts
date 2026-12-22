// The homepage hero: the 3D mascot. Click it (or press "Mutate") and the next mutation lands
// on it, the "tests" run, and the mutant is either killed (it eases back) or survives.

import * as THREE from 'three';
import { createFigure } from './figure';
import { inSeason, KILLED, MUTATIONS, shuffle, statusOf, SURVIVED, SURVIVED_NOTE, type Mutation } from './mutations';
import { prefersReducedMotion, renderLoop, webglAvailable } from './toon';

export async function mountHero(host: HTMLElement): Promise<void> {
  if (!webglAvailable()) return;
  const stage = host.querySelector<HTMLElement>('[data-hero-stage]')!;
  const button = host.querySelector<HTMLButtonElement>('[data-hero-mutate]')!;
  // One chip per mutation, in and out of season, all stacked in one spot; the current one is
  // shown (see the CSS).
  const chips = [...host.querySelectorAll<HTMLElement>('[data-hero-chips] > .mutation-chip')];
  const run = host.querySelector<HTMLElement>('[data-hero-run]')!;
  const testName = host.querySelector<HTMLElement>('[data-hero-test]')!;
  const verdict = host.querySelector<HTMLElement>('[data-hero-verdict]')!;
  const note = host.querySelector<HTMLElement>('[data-hero-note]')!;
  const status = host.querySelector<HTMLElement>('[data-hero-status]')!;
  const still = prefersReducedMotion();

  const figure = await createFigure(host);
  const { canvas, looks } = figure;

  stage.append(canvas);
  // The canvas fades in over the still once it has drawn its first frame (see the CSS).
  let drawn = false;

  const resize = () => {
    figure.resize(stage);
    loop.wake();
  };

  const pointer = new THREE.Vector2();
  const look = new THREE.Vector2();
  window.addEventListener(
    'pointermove',
    (e) => {
      const r = canvas.getBoundingClientRect();
      pointer.set(((e.clientX - r.left) / r.width) * 2 - 1, -(((e.clientY - r.top) / r.height) * 2 - 1));
      pointer.clampScalar(-1.3, 1.3);
      loop.wake();
    },
    { passive: true },
  );

  // ---- mutations
  // Clicks step through today's mutations, shuffled afresh each lap, and each one starts at once:
  // whatever is still on the potato eases off while the next one comes in, so rapid clicks can
  // have several easing off together. looks.ts poses the potato from all of them.
  // Seasonal ones can be seen out of season with ?date=2027-01-01.
  const date = new URLSearchParams(location.search).get('date');
  const playlist = inSeason(date ? new Date(`${date}T12:00`) : new Date());
  let lap = shuffle(playlist);
  const MUTATE = 0.7;
  const TESTING = 0.9;
  const REVERT = 0.6;
  let active: Mutation | null = null;
  let shown = 0; // how far into `active` the potato is
  let from = 0; // where `active` started from: 0, unless it came back round while easing off
  let leaving: { m: Mutation; from: number; start: number }[] = [];
  const leftOf = (l: (typeof leaving)[number], now: number) => l.from * Math.max(0, 1 - (now - l.start) / REVERT);
  // How long a survivor's results stay up, long enough to read its note. The survivor itself
  // stays on the potato ('standing') once they fade and the button comes back.
  const SURVIVOR_HOLD = 4;
  let phase: 'idle' | 'mutating' | 'testing' | 'verdict' | 'reverting' | 'standing' = 'idle';
  let phaseStart = 0;
  let next = 0;
  // While the spinner runs, the test name flicks through every test, one a tick, so it reads as
  // the whole suite running, and lands on the mutant's own test as its verdict comes in.
  const TICK = 0.06;
  const TICKS = Math.round((MUTATE + TESTING) / TICK);
  let at = 0; // the active mutation's place in the lap
  let runStart = 0;
  const runningTest = (now: number) => {
    const left = Math.max(0, TICKS - Math.floor((now - runStart) / TICK));
    return lap[(((at - left) % lap.length) + lap.length) % lap.length].test;
  };
  const show = (t: number) => {
    shown = t;
    looks.set(active!.look, t);
  };

  // A squash on each click, so a tap registers the moment it lands: the potato drops onto its
  // shadow and wobbles back up.
  const BOOP = 0.4;
  let boopAt = -Infinity;
  const boop = (now: number) => {
    const k = (now - boopAt) / BOOP;
    return k < 1 ? 0.08 * (1 - k) ** 2 * Math.cos(k * 3 * Math.PI) : 0;
  };

  const mutate = () => {
    const now = performance.now() / 1000;
    if (!still) boopAt = now;
    if (active && shown > 0) {
      if (still) looks.set(active.look, 0);
      else leaving.push({ m: active, from: shown, start: now });
    }
    if (next === lap.length) {
      lap = shuffle(playlist, lap);
      next = 0;
    }
    at = next++;
    active = lap[at];
    // If it is still easing off from a lap ago, it turns round from there.
    const back = leaving.find((l) => l.m === active);
    from = back ? leftOf(back, now) : 0;
    leaving = leaving.filter((l) => l !== back);
    shown = from;
    chips.forEach((c, j) => c.classList.toggle('is-on', MUTATIONS[j] === active));
    runStart = now;
    testName.textContent = still ? active.test : runningTest(now);
    verdict.textContent = active.survives ? SURVIVED : KILLED;
    note.textContent = active.survives ? SURVIVED_NOTE : '';
    run.dataset.state = 'running';
    status.textContent = '';
    host.dataset.mutation = 'on';
    phase = 'mutating';
    phaseStart = now;
    loop.wake();
  };
  button.addEventListener('click', mutate);
  canvas.addEventListener('click', mutate);
  canvas.style.cursor = 'pointer';

  const step = (now: number) => {
    for (const l of leaving) looks.set(l.m.look, leftOf(l, now));
    leaving = leaving.filter((l) => now - l.start < REVERT);
    if (!active) return;
    const t = now - phaseStart;
    if (!still && (phase === 'mutating' || phase === 'testing')) testName.textContent = runningTest(now);
    if (phase === 'mutating') {
      show(still ? 1 : from + (1 - from) * Math.min(1, t / MUTATE));
      if (t >= MUTATE) {
        phase = 'testing';
        phaseStart = now;
      }
    } else if (phase === 'testing') {
      if (t >= TESTING) {
        phase = 'verdict';
        phaseStart = now;
        testName.textContent = active.test;
        run.dataset.state = active.survives ? 'survived' : 'killed';
        status.textContent = statusOf(active);
      }
    } else if (phase === 'verdict' && active.survives && t >= SURVIVOR_HOLD) {
      phase = 'standing';
      host.dataset.mutation = 'off';
    } else if (phase === 'verdict' && !active.survives && t >= 1.1) {
      phase = 'reverting';
      phaseStart = now;
      // The chip and the test run fade out as the potato goes back, and the button returns
      // (see the CSS).
      host.dataset.mutation = 'off';
    } else if (phase === 'reverting') {
      show(still ? 0 : Math.max(0, 1 - t / REVERT));
      if (t >= REVERT) {
        active = null;
        phase = 'idle';
      }
    }
  };

  const loop = renderLoop(stage, (now, dt) => {
    step(now);
    // The gaze eases after the pointer; with reduced motion it jumps there (the frame a pointer
    // move wakes has no elapsed time to ease by, and no frames follow it).
    if (still) look.copy(pointer);
    else look.lerp(pointer, 1 - Math.exp(-dt * 4));
    figure.pose(still ? null : now, look, still ? 0 : boop(now));
    figure.render();
    if (!drawn) {
      drawn = true;
      host.classList.add('is-3d');
      // The canvas now carries the description; the still under it is only a picture.
      host.querySelector('.mascot-hero__still')?.setAttribute('aria-hidden', 'true');
    }
    // With reduced motion nothing moves by itself, so frames stop once nothing is pending: idle,
    // or a survivor left standing.
    const settled = phase === 'idle' || phase === 'standing';
    return !still || !settled || leaving.length > 0;
  });

  new ResizeObserver(resize).observe(stage);
  resize();
}
