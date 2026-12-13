// The homepage hero: the 3D mascot. Click it (or press "Mutate") and the next mutation lands
// on it, the "tests" run, and the mutant is either killed (it eases back) or survives.

import * as THREE from 'three';
import { KILLED, MUTATIONS, statusOf, SURVIVED, SURVIVED_NOTE, type Operator } from './mutations';
import { ease, INK, loadMascot, outlineMaterial, prefersReducedMotion, renderLoop, setKey, webglAvailable, type Mascot } from './toon';

const leafDrop = new THREE.Vector3();

/** Bends the eye stalk over: its Droop key, with the stalk eye carried along to match. */
function droop(m: Mascot, t: number): void {
  setKey(m, 'Droop', t);
  const tip = m.parts.get('StalkTip');
  const to = m.parts.get('StalkTipDroop');
  if (!tip || !to) return;
  tip.userData.rest ??= { p: tip.position.clone(), q: tip.quaternion.clone() };
  const rest = tip.userData.rest as { p: THREE.Vector3; q: THREE.Quaternion };
  tip.position.lerpVectors(rest.p, to.position, t);
  tip.quaternion.slerpQuaternions(rest.q, to.quaternion, t);
}

/** Turns the potato glowing green, 0 to 1. Set up by mountHero, which owns the materials. */
let glowTo: (t: number) => void = () => {};

/** How each mutation looks: moves the potato `t` of the way into it (0 = original, 1 = mutated). */
const APPLY: Record<Operator, (m: Mascot, t: number) => void> = {
  Equality: (m, t) => {
    const s = Math.max(0.0001, ease.outBack(t));
    for (const n of ['MutantEye', 'MutantRim', 'MutantPupil', 'MutantGlint']) m.parts.get(n)?.scale.setScalar(s);
  },
  Boolean: (m, t) => setKey(m, 'Frown', ease.inOut(t)),
  Arithmetic: (_, t) => glowTo(ease.inOut(t)),
  Comparison: (m, t) => droop(m, ease.outBack(t)),
  BlockRemoval: (m, t) => {
    for (let i = 0; i < 4; i++) {
      const p = m.parts.get(`LeafPivot${i}`);
      if (!p) continue;
      const k = Math.min(1, Math.max(0, t * 1.4 - i * 0.1));
      p.userData.rest ??= p.position.clone();
      leafDrop.set(0, -2.2 * k * k, 0.3 * k);
      p.position.copy(p.userData.rest).add(leafDrop);
      p.rotation.x = 2 * k;
      p.scale.setScalar(Math.max(0.0001, 1 - k));
    }
  },
  Logical: (m, t) => {
    const flip = m.parts.get('Flip');
    if (flip) flip.rotation.z = Math.PI * ease.outBack(t);
  },
  String: (m, t) => setKey(m, 'Boxy', ease.outBack(t)),
  Update: (m, t) => setKey(m, 'Spiky', ease.outBack(t)),
};

/**
 * Gives each face of the Boxy body its own tone. The toon shading has two flat bands, and the
 * box's front, top and left faces all fall in the lit one, so they would read as one surface.
 * Instead the top is lifted and the sides and bottom dropped, a flat tone per face, fading in
 * with the Boxy key. A point's face is the axis it is furthest along, relative to the box's size.
 */
function shadeBoxFaces(mesh: THREE.Mesh, skin: THREE.MeshToonMaterial): void {
  const key = mesh.morphTargetDictionary?.Boxy;
  const delta = key === undefined ? undefined : mesh.geometry.morphAttributes.position?.[key];
  if (key === undefined || !delta) return;
  // The box's extent, from the vertices at full Boxy.
  const base = mesh.geometry.attributes.position;
  const box = new THREE.Box3();
  const p = new THREE.Vector3();
  const d = new THREE.Vector3();
  for (let i = 0; i < base.count; i++) {
    d.fromBufferAttribute(delta, i);
    box.expandByPoint(mesh.geometry.morphTargetsRelative ? p.fromBufferAttribute(base, i).add(d) : d);
  }
  const uniforms = {
    boxCenter: { value: box.getCenter(new THREE.Vector3()) },
    boxHalf: { value: box.getSize(new THREE.Vector3()).multiplyScalar(0.5) },
    boxy: { value: 0 },
  };
  mesh.onBeforeRender = () => {
    uniforms.boxy.value = mesh.morphTargetInfluences?.[key] ?? 0;
  };
  skin.onBeforeCompile = (shader) => {
    Object.assign(shader.uniforms, uniforms);
    shader.vertexShader = shader.vertexShader
      .replace('#include <common>', '#include <common>\nvarying vec3 vBoxPos;')
      .replace('#include <morphtarget_vertex>', '#include <morphtarget_vertex>\nvBoxPos = transformed;');
    shader.fragmentShader = shader.fragmentShader
      .replace('#include <common>', '#include <common>\nvarying vec3 vBoxPos;\nuniform vec3 boxCenter, boxHalf;\nuniform float boxy;')
      .replace(
        '#include <dithering_fragment>',
        `#include <dithering_fragment>
        const float TOP = 1.12, SIDE = 0.86, BOTTOM = 0.8, FRONT = 1.0, BACK = 0.86;
        vec3 q = vBoxPos - boxCenter;
        vec3 u = abs(q) / boxHalf;
        // Which face: a soft (one pixel) choice of the largest axis, so face borders don't alias.
        float aa = max(fwidth(u.x) + fwidth(u.y) + fwidth(u.z), 1e-4);
        float fx = smoothstep(-aa, aa, u.x - max(u.y, u.z));
        float fy = smoothstep(-aa, aa, u.y - max(u.x, u.z));
        float fz = smoothstep(-aa, aa, u.z - max(u.x, u.y));
        float shade = (fx * SIDE + fy * (q.y > 0.0 ? TOP : BOTTOM) + fz * (q.z > 0.0 ? FRONT : BACK)) / max(fx + fy + fz, 1e-4);
        gl_FragColor.rgb *= mix(1.0, shade, smoothstep(0.5, 1.0, boxy));`,
      );
  };
  skin.customProgramCacheKey = () => 'box-faces';
}

export async function mountHero(host: HTMLElement): Promise<void> {
  if (!webglAvailable()) return;
  const stage = host.querySelector<HTMLElement>('[data-hero-stage]')!;
  const button = host.querySelector<HTMLButtonElement>('[data-hero-mutate]')!;
  // One chip per mutation, all stacked in one spot; the current one is shown (see the CSS).
  const chips = [...host.querySelectorAll<HTMLElement>('[data-hero-chips] > .mutation-chip')];
  const run = host.querySelector<HTMLElement>('[data-hero-run]')!;
  const testName = host.querySelector<HTMLElement>('[data-hero-test]')!;
  const verdict = host.querySelector<HTMLElement>('[data-hero-verdict]')!;
  const note = host.querySelector<HTMLElement>('[data-hero-note]')!;
  const status = host.querySelector<HTMLElement>('[data-hero-status]')!;
  const still = prefersReducedMotion();

  const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true });
  renderer.setPixelRatio(Math.min(2, devicePixelRatio));
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  const canvas = renderer.domElement;
  canvas.className = 'mascot-hero__canvas';
  canvas.setAttribute('role', 'img');
  canvas.setAttribute('aria-label', 'The Mutato mascot in 3D: a potato with one big eye, an eye on a stalk, four leafy sprouts and an orbit ring');

  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(28, 1, 0.1, 50);
  camera.position.set(0, 1.15, 8.1);
  camera.lookAt(0, 1.05, 0);
  scene.add(new THREE.HemisphereLight(0xfff6e0, 0x8a7a60, 1.3));
  const sun = new THREE.DirectionalLight(0xffffff, 2.2);
  sun.position.set(-3, 4, 4);
  scene.add(sun);

  const mascot = await loadMascot('/mascot/mascot.glb');
  // Wrap the mascot: `turn` follows the pointer, `flip` turns it over around its middle.
  const turn = new THREE.Group();
  const flip = new THREE.Group();
  flip.name = 'Flip';
  flip.position.y = 1.0;
  mascot.root.position.y -= 1.0;
  mascot.parts.set('Flip', flip);
  flip.add(mascot.root);
  turn.add(flip);
  scene.add(turn);
  for (const n of ['MutantEye', 'MutantRim', 'MutantPupil', 'MutantGlint']) mascot.parts.get(n)?.scale.setScalar(0.0001);

  // The glow: the skin turns lime and lights up, its outline turns bright green and thickens
  // into a halo, and the aura behind (CSS, --glow) brightens. The body gets its own materials.
  const skins: THREE.MeshToonMaterial[] = [];
  const halos: THREE.MeshBasicMaterial[] = [];
  mascot.parts.get('Body')?.traverse((o) => {
    const mesh = o as THREE.Mesh;
    if (!mesh.isMesh) return;
    if (mesh.name.endsWith('__outline')) {
      const halo = outlineMaterial(0.022);
      mesh.material = halo;
      halos.push(halo);
    } else {
      const skin = (mesh.material as THREE.MeshToonMaterial).clone();
      mesh.material = skin;
      skins.push(skin);
      shadeBoxFaces(mesh, skin);
    }
  });
  const potato = skins[0]?.color.clone() ?? new THREE.Color();
  const lime = new THREE.Color(0x9dff4a);
  const ink = new THREE.Color(INK);
  const neon = new THREE.Color(0x5dff2a);
  glowTo = (t) => {
    for (const skin of skins) {
      skin.color.lerpColors(potato, lime, t);
      skin.emissive.copy(neon);
      skin.emissiveIntensity = 0.55 * t;
    }
    for (const halo of halos) {
      halo.color.lerpColors(ink, neon, t);
      halo.userData.outline.value = 0.022 + 0.05 * t;
    }
    host.style.setProperty('--glow', String(t));
  };

  // Eyes that watch a point just in front of the screen, which follows the pointer, so they keep
  // looking out at you as the potato turns. Each pupil (and its glint) has its origin at its
  // eyeball's centre, so turning it rolls it over the eyeball. `reach` caps the roll, in radians,
  // so the pupil never slides under the skin or round the back of the eyeball.
  const lookers = (
    [
      ['Pupil', 'Glint', 0.42],
      ['MutantPupil', 'MutantGlint', 0.5],
      ['StalkPupil', 'StalkGlint', 0.7],
    ] as const
  ).flatMap(([p, g, reach]) => {
    const pupil = mascot.parts.get(p) as THREE.Mesh | undefined;
    const glint = mascot.parts.get(g);
    if (!pupil || !glint) return [];
    // Where the pupil points at rest: from the eyeball's centre (its origin) to the cap's middle.
    pupil.geometry.computeBoundingBox();
    const axis = pupil.geometry.boundingBox!.getCenter(new THREE.Vector3()).normalize();
    return [{ pupil, glint, axis, reach }];
  });
  const gaze = new THREE.Vector3();
  const straight = new THREE.Quaternion();
  const toward = new THREE.Vector3();
  const aim = new THREE.Quaternion();
  const lookAt = (target: THREE.Vector3) => {
    turn.updateMatrixWorld(true);
    for (const l of lookers) {
      // The target in the eyeball's frame (the pupil's parent), from the eyeball's centre.
      toward.copy(target);
      l.pupil.parent!.worldToLocal(toward).sub(l.pupil.position).normalize();
      aim.setFromUnitVectors(l.axis, toward);
      const angle = 2 * Math.acos(Math.min(1, Math.abs(aim.w)));
      if (angle > l.reach) aim.slerp(straight, 1 - l.reach / angle);
      l.pupil.quaternion.copy(aim);
      l.glint.quaternion.copy(aim);
    }
  };

  // The floating dots lap the potato round the ring's centre, on a circle standing up from it:
  // the ring's x and y axes, where the ring itself lies along x and z.
  const ring = mascot.parts.get('Ring');
  const dots = [0, 1, 2, 3].map((i) => mascot.parts.get(`Dot${i}`)).filter((o): o is THREE.Object3D => !!o);
  const dotPhase = dots.map((_, i) => i * 1.7);

  // Each eye blinks on its own clock, squashing flat around its centre (its mount) and back.
  // The flat mascot (components/Mascot.astro) blinks its two eyes on the same clocks.
  const blinkers = (
    [
      ['EyeMount', 4.2],
      ['MutantEyeMount', 4.6],
      ['StalkTip', 3.8],
    ] as const
  ).flatMap(([name, period]) => {
    const o = mascot.parts.get(name);
    return o ? [{ o, period }] : [];
  });
  /** How open an eye is, 1 to 0.1: shut and open again over the last 8% of each period. */
  const openness = (now: number, period: number) => {
    const p = (now % period) / period;
    if (p < 0.92) return 1;
    return 1 - 0.9 * ease.inOut(p < 0.96 ? (p - 0.92) / 0.04 : (1 - p) / 0.04);
  };

  stage.append(canvas);
  // The canvas fades in over the still once it has drawn its first frame (see the CSS).
  let drawn = false;

  const resize = () => {
    const { width, height } = stage.getBoundingClientRect();
    renderer.setSize(width, height, false);
    camera.aspect = width / Math.max(1, height);
    camera.updateProjectionMatrix();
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
  // Clicks step through MUTATIONS in order, looping, and each one starts at once: whatever is
  // still on the potato eases off while the next one comes in, so rapid clicks can have several
  // easing off together. Each operator moves its own parts, so they don't fight.
  type Mutation = (typeof MUTATIONS)[number];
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
  let at = 0; // the active mutation's place in MUTATIONS
  let runStart = 0;
  const runningTest = (now: number) => {
    const left = Math.max(0, TICKS - Math.floor((now - runStart) / TICK));
    return MUTATIONS[(((at - left) % MUTATIONS.length) + MUTATIONS.length) % MUTATIONS.length].test;
  };
  const show = (t: number) => {
    shown = t;
    APPLY[active!.operator](mascot, t);
  };

  // A squash on each click, so a tap registers the moment it lands: the potato drops onto its
  // shadow and wobbles back up.
  const BOOP = 0.4;
  let boopAt = -Infinity;
  const boop = (now: number) => {
    const k = (now - boopAt) / BOOP;
    const a = k < 1 ? 0.08 * (1 - k) ** 2 * Math.cos(k * 3 * Math.PI) : 0;
    turn.scale.set(1 + a / 2, 1 - a, 1 + a / 2);
  };

  const mutate = () => {
    const now = performance.now() / 1000;
    if (!still) boopAt = now;
    if (active && shown > 0) {
      if (still) APPLY[active.operator](mascot, 0);
      else leaving.push({ m: active, from: shown, start: now });
    }
    const i = next;
    next = (next + 1) % MUTATIONS.length;
    active = MUTATIONS[i];
    // If it is still easing off from a lap ago, it turns round from there.
    const back = leaving.find((l) => l.m === active);
    from = back ? leftOf(back, now) : 0;
    leaving = leaving.filter((l) => l !== back);
    shown = from;
    chips.forEach((c, j) => c.classList.toggle('is-on', j === i));
    at = i;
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
    for (const l of leaving) APPLY[l.m.operator](mascot, leftOf(l, now));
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
    turn.rotation.y = look.x * 0.4;
    turn.rotation.x = -look.y * 0.12;
    if (!still) {
      // A ±2° rock every five seconds, lifting a little at each end of the swing, as the flat
      // mascot (components/Mascot.astro) rocks.
      const swing = Math.cos(now * ((2 * Math.PI) / 5));
      turn.rotation.z = swing * ((2 * Math.PI) / 180);
      turn.position.y = swing * swing * 0.02;
      boop(now);
    }
    // The gaze is aimed with the eyes open: a squashed eyeball would skew it.
    for (const b of blinkers) b.o.scale.y = 1;
    lookAt(gaze.set(look.x * 3, 1.05 + look.y * 2.2, 5));
    if (!still) for (const b of blinkers) b.o.scale.y = openness(now, b.period);
    const stalk = mascot.parts.get('StalkPivot');
    if (stalk) stalk.rotation.z = -look.x * 0.12 + (still ? 0 : Math.sin(now * 1.1) * 0.03);
    if (ring && !still) {
      dots.forEach((d, i) => {
        const a = now * 0.5 + dotPhase[i];
        const r = 1.2 + (i % 2 ? 0.12 : -0.08);
        d.position.set(Math.cos(a) * r, Math.sin(a) * r, 0).applyQuaternion(ring.quaternion).add(ring.position);
      });
    }
    renderer.render(scene, camera);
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
