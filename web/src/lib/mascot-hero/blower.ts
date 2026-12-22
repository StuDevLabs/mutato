// The New Year party blower: a paper tube that unrolls as the potato blows and springs back into a
// coil, and the streamers and confetti that fly out with it.

import * as THREE from 'three';
import type { Mascot } from './toon';

/** Seconds from one toot to the next. */
const TOOT = 2.6;

// The paper's coil: its tightest radius, and how far apart its turns lie.
const CORE = 0.05;
const TURN = 0.062;
/** How thick the paper is in the coil, against blown out. */
const FLAT = 0.22;
const STEPS = 128;

const COLORS = [0xe5392e, 0xffc629, 0x3fa34d, 0x3b8df2, 0x7a4fd6, 0xff7ab8];
const CONFETTI = 54;
const STREAMERS = 8;
const FLIGHT = 2.2;

export interface Blower {
  /** Puts it at `strength` (0 = gone, 1 = in full swing). `now` null holds it blown out. */
  apply(strength: number, now: number | null): void;
}

/** How far out the paper rests: enough that its coil hangs clear of the face. */
const REST = 0.34;

/** How hard the potato is blowing, 0 to 1, `t` seconds into a toot: a puff, a hold, and let go. */
function puff(t: number): number {
  if (t < 0.22) return Math.sin((t / 0.22) * (Math.PI / 2));
  if (t < 0.95) return 1 - 0.03 * (1 + Math.sin(t * 60)) * Math.min(1, (0.95 - t) * 4);
  if (t < 1.35) return ((1.35 - t) / 0.4) ** 1.6;
  return 0;
}

export function createBlower(mascot: Mascot): Blower {
  const mount = mascot.parts.get('BlowerMount');
  const papers = ['BlowerPaperA', 'BlowerPaperB'].flatMap((name) => {
    const mesh = mascot.parts.get(name) as THREE.Mesh | undefined;
    if (!mesh?.isMesh) return [];
    // It moves out of the bounds it was loaded with.
    mesh.traverse((o) => (o.frustumCulled = false));
    const { position, normal } = mesh.geometry.attributes;
    return [{ position, normal, straight: position.clone(), out: normal.clone() }];
  });
  if (!mount || !papers.length) return { apply: () => {} };

  let start = Infinity;
  let end = -Infinity;
  for (const { straight } of papers)
    for (let i = 0; i < straight.count; i++) {
      start = Math.min(start, straight.getX(i));
      end = Math.max(end, straight.getX(i));
    }
  const length = end - start;

  // The paper's middle line at each step along it: where it is and which way it heads.
  const xs = new Float32Array(STEPS + 1);
  const ys = new Float32Array(STEPS + 1);
  const headings = new Float32Array(STEPS + 1);
  let unrolled = -1;
  const unroll = (out: number) => {
    if (out === unrolled) return;
    unrolled = out;
    const flat = out * length;
    const ds = length / STEPS;
    xs[0] = start;
    for (let i = 1; i <= STEPS; i++) {
      const s = (i - 0.5) * ds;
      // Past the flat part it winds inward: the more paper is still to come, the wider the turn.
      const radius = Math.sqrt(CORE * CORE + ((length - s) * TURN) / Math.PI);
      headings[i] = headings[i - 1] + (s > flat ? ds / radius : 0);
      xs[i] = xs[i - 1] + Math.cos(headings[i]) * ds;
      ys[i] = ys[i - 1] + Math.sin(headings[i]) * ds;
    }
    for (const { position, normal, straight, out: rest } of papers) {
      for (let i = 0; i < straight.count; i++) {
        const s = straight.getX(i) - start;
        const f = Math.min(STEPS, (s / length) * STEPS);
        const a = Math.min(STEPS - 1, Math.floor(f));
        const w = f - a;
        const heading = headings[a] + (headings[a + 1] - headings[a]) * w;
        const cos = Math.cos(heading);
        const sin = Math.sin(heading);
        const blown = Math.min(1, Math.max(0, (flat - s) / 0.12 + 0.2));
        const y = straight.getY(i) * (FLAT + (1 - FLAT) * blown);
        position.setXYZ(i, xs[a] + (xs[a + 1] - xs[a]) * w - sin * y, ys[a] + (ys[a + 1] - ys[a]) * w + cos * y, straight.getZ(i));
        const nx = rest.getX(i);
        const ny = rest.getY(i);
        normal.setXYZ(i, cos * nx - sin * ny, sin * nx + cos * ny, rest.getZ(i));
      }
      position.needsUpdate = true;
      normal.needsUpdate = true;
    }
  };

  // ---- what flies out: flat scraps, and curly paper streamers
  class Curl extends THREE.Curve<THREE.Vector3> {
    constructor() {
      super();
    }
    override getPoint(t: number, target = new THREE.Vector3()) {
      const a = t * 5 * Math.PI;
      return target.set(0.05 * Math.cos(a), (t - 0.5) * 0.42, 0.05 * Math.sin(a));
    }
  }
  const paint = () => new THREE.MeshBasicMaterial({ side: THREE.DoubleSide });
  const swarm = (geometry: THREE.BufferGeometry, count: number, speed: number) => {
    const mesh = new THREE.InstancedMesh(geometry, paint(), count);
    mesh.frustumCulled = false;
    mesh.visible = false;
    const pieces = Array.from({ length: count }, (_, i) => {
      // Scattered without Math.random, so the party looks the same every time.
      const r = (k: number) => (Math.sin((i + 1) * k) * 43758.5453) % 1;
      mesh.setColorAt(i, new THREE.Color(COLORS[i % COLORS.length]));
      // Fanned out, mostly up.
      const aim = new THREE.Vector3(r(12.9) * 2.6 - 0.2, 2 + Math.abs(r(78.2)) * 3, r(37.7) * 1.2 + 0.6).multiplyScalar(speed);
      return { aim, spin: new THREE.Vector3(r(3.1) * 9, r(5.7) * 9, r(9.3) * 9), late: Math.abs(r(23.4)) * 0.16, sway: r(41.9) * 6 };
    });
    mascot.root.add(mesh);
    return { mesh, pieces };
  };
  const swarms = [swarm(new THREE.PlaneGeometry(0.075, 0.05), CONFETTI, 1), swarm(new THREE.TubeGeometry(new Curl(), 40, 0.013, 5), STREAMERS, 1.15)];

  const cheeks = ['CheekL', 'CheekR'].map((name) => mascot.parts.get(name));
  const tip = new THREE.Vector3();
  const piece = new THREE.Object3D();
  let since: number | null = null;

  const apply = (strength: number, now: number | null) => {
    mount.visible = strength > 0.001;
    if (!mount.visible) {
      since = null;
      for (const { mesh } of swarms) mesh.visible = false;
      return;
    }
    mount.scale.setScalar(strength);
    // The first toot waits for the blower to be in the mouth.
    if (now !== null) since ??= now + 0.45;
    const clock = now === null || since === null ? null : now - since;
    const t = clock === null ? 0 : clock % TOOT;
    const blow = clock === null ? 1 : clock < 0 ? 0 : puff(t);
    unroll(REST + (1 - REST) * blow);
    // The cheeks fill with each puff.
    for (const cheek of cheeks) cheek?.scale.multiplyScalar(1 + 0.35 * blow * strength);

    // Launched from where the paper ends when it is blown out.
    tip.set(end, 0, 0).applyQuaternion(mount.quaternion).add(mount.position);
    for (const { mesh, pieces } of swarms) {
      mesh.visible = clock !== null && clock >= 0;
      if (!mesh.visible) continue;
      pieces.forEach((p, i) => {
        const age = t - 0.12 - p.late;
        const life = age / FLIGHT;
        const size = age > 0 && life < 1 ? strength * Math.min(1, age * 12, (1 - life) * 5) : 0;
        // Thrown up, slowed by the air, then fluttering down.
        const thrown = (1 - Math.exp(-2.4 * Math.max(0, age))) / 2.4;
        piece.position.copy(p.aim).multiplyScalar(thrown).add(tip);
        piece.position.y -= 0.42 * Math.max(0, age) ** 2;
        piece.position.x += 0.05 * Math.sin(age * 5 + p.sway);
        piece.rotation.set(p.spin.x * age, p.spin.y * age, p.spin.z * age);
        piece.scale.setScalar(Math.max(0.0001, size));
        piece.updateMatrix();
        mesh.setMatrixAt(i, piece.matrix);
      });
      mesh.instanceMatrix.needsUpdate = true;
    }
  };
  return { apply };
}
