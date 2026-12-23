// What some mutations put on the mascot: a Santa hat, a crown, a rotor, shades, a space suit, a
// party hat and blower, a jacket, a snowman's things, and the marks of a regular potato. Each hangs
// under an empty the web viewer (src/lib/mascot-hero/looks.ts) looks up by name, scales up from
// nothing about that empty, and hides at rest:
//
//   StalkPivot -> SantaMount -> SantaHat, SantaFluff (the drooped stalk eye is the hat's bobble)
//              -> CrownMount -> Crown, CrownJewels
//              -> RotorMount -> Rotor (spins about its own up axis), round the stalk
//              -> PartyHatMount -> PartyHat, PartyHatFrill, PartyHatPom, PartyHatSpots
//              -> TopHatMount -> TopHat, TopHatBand, TopHatSeam
//              -> BubbleMount -> Bubble, BubbleRing: the space suit's second helmet,
//                 round the stalk eye. Not under StalkTip, which squashes as the eye blinks
//   Mascot     -> ShadesMount -> Shades, ShadesLens, ShadesGlint
//              -> SpaceMount -> Helmet, HelmetRim, Visor, Backpack, Antenna, Beacon
//              -> BlowerMount -> BlowerPipe, BlowerPaperA, BlowerPaperB
//              -> JacketMount -> Jacket, JacketLapels, JacketSeams, JacketZips, JacketStuds
//              -> CarrotMount -> Carrot, CarrotSeam
//              -> ScarfMount -> Scarf, ScarfFringe, ScarfSeam
//              -> SnowMount -> SnowBall, SnowButtons: at the snowball's foot
//              -> TwigMount0, TwigMount1 -> Twig<i>, TwigSeam<i>
//   LeafPivot2, LeafPivot3 -> Sleeve2, Sleeve3 -> SleeveArm<i>, SleeveZip<i>
//   Body       -> SpudMarks

import bpy from 'bpy';
import { Vector } from 'mathutils';
import { BODY_CENTER, SPROUTS, empty, faceAt, parentKeep, skinAt } from './mascot.js';
import { COLORS, addOutline, bezier, boxesData, ellipsoid, latheData, lumpField, meshObject, ringData, rng, sample, sphereData, svg, toonMaterial, tubeData } from './potato.js';

export function buildProps({ roles, collection }, { outline = true } = {}) {
  const col = bpy.data.collections.get(collection);
  const part = (role) => bpy.data.objects.get(roles[role]);
  const names = [];
  const mount = (name, at, parent) => empty(name, at, part(parent), col, roles);
  const add = (ob, parent, { line = true } = {}) => {
    names.push(ob.name);
    parentKeep(ob, parent);
    if (outline && line) addOutline(ob);
    return ob;
  };
  const at = (role) => part(role).matrix_world.translation.toArray();
  bpy.context.view_layer.update();

  const joined = (pieces) => {
    const verts = [];
    const faces = [];
    for (const p of pieces) {
      const first = verts.length;
      verts.push(...p.verts);
      faces.push(...p.faces.map((f) => f.map((i) => i + first)));
    }
    return { verts, faces };
  };
  // A flat blob lying on a surface at `c`, facing `out`: `w` across, `h` up it, `thick` proud.
  const disc = (c, out, w, h, thick, [rings, segs] = [4, 12]) => {
    const o = Vector(out).normalized();
    const u = (Math.abs(o.z) < 0.95 ? Vector([0, 0, 1]) : Vector([0, 1, 0])).cross(o).normalized();
    const v = o.cross(u);
    return sphereData(rings, segs, (d) => u.mul(d[0] * w).add(v.mul(d[1] * h)).add(o.mul(d[2] * thick)).add(Vector(c)).toArray());
  };

  const mRed = toonMaterial('Red', COLORS.red);
  const mGold = toonMaterial('Gold', COLORS.gold);
  const mFluff = toonMaterial('Fluff', COLORS.white, { shadow: 0.88 });
  const mShades = toonMaterial('Shades', COLORS.ink, { shadow: 1 });
  const mGlint = toonMaterial('ShadesGlint', COLORS.white, { shadow: 1 });
  const mLens = toonMaterial('Lens', COLORS.lens, { shadow: 1 });
  const mParty = toonMaterial('Party', COLORS.party);
  const mMark = toonMaterial('SpudMark', COLORS.mark, { shadow: 1 });
  const mLeather = toonMaterial('Leather', COLORS.leather);
  const mLapel = toonMaterial('Lapel', COLORS.lapel);
  const mSeam = toonMaterial('Seam', COLORS.seam, { shadow: 1 });
  const mMetal = toonMaterial('Metal', COLORS.metal);
  const mPack = toonMaterial('Pack', COLORS.metal);
  const mVisor = toonMaterial('Visor', COLORS.glass, { shadow: 1 });
  const mBubble = toonMaterial('Bubble', COLORS.glass, { shadow: 1 });
  const mLeaf = toonMaterial('Leaf', COLORS.leaf);

  // ---- Santa hat: a cone that rises off the head and flops over to where the stalk eye hangs
  // when it droops, with a fluffy brim round the head and a fluffy collar behind the eye.
  {
    const base = [0.03, 0, 1.4];
    const m = mount('SantaMount', base, 'StalkPivot');
    const bobble = Vector(at('StalkTipDroop'));
    const end = bobble.add(Vector([-0.03, 0.03, 0.13]));
    const path = [base, [-0.04, 0, 2.15], [0.62, -0.1, 2.36], end.toArray()];
    const cone = tubeData(sample((t) => bezier(...path, t), 22), (t) => 0.09 + 0.41 * Math.pow(1 - t, 1.25), 24);
    add(meshObject('SantaHat', cone.verts, cone.faces, mRed, col), m);
    // Tufts all round: the brim's thickness swells and dips.
    const tufts = (r, n) => (a) => r * (0.88 + 0.2 * Math.abs(Math.sin((n * a) / 2)));
    const brim = ringData(0.5, 0.45, tufts(0.105, 13), { segs: 78, sides: 8 });
    const collar = ringData(0.075, 0.075, tufts(0.06, 6), { segs: 36, sides: 8 });
    const turn = end.sub(Vector(path[2])).to_track_quat('Z', 'Y').to_matrix();
    const first = brim.verts.length;
    const verts = [
      ...brim.verts.map((v) => v.map((x, i) => x + base[i])),
      ...collar.verts.map((v) => turn.matmul(Vector(v)).add(end).toArray()),
    ];
    const faces = [...brim.faces, ...collar.faces.map((f) => f.map((i) => i + first))];
    add(meshObject('SantaFluff', verts, faces, mFluff, col), m);
  }

  // ---- crown: a band with five points, a ball on each and jewels round the band. The stalk
  // comes up through the middle.
  {
    const base = [0.03, -0.02, 1.4];
    const m = mount('CrownMount', base, 'StalkPivot');
    const POINTS = 5;
    const SEGS = POINTS * 12;
    const verts = [];
    const faces = [];
    // Each segment: the outside's bottom and top, then the inside's top and bottom.
    for (let i = 0; i < SEGS; i++) {
      // A point faces the camera (-Y).
      const a = (2 * Math.PI * i) / SEGS - Math.PI / 2;
      const f = (i * POINTS) / SEGS;
      const top = 0.2 + 0.24 * Math.abs(2 * Math.abs(f - Math.round(f)) - 1);
      const ring = (r, z) => verts.push([base[0] + r * Math.cos(a), base[1] + r * Math.sin(a), base[2] + z]);
      ring(0.42, 0);
      ring(0.42 + top * 0.2, top);
      ring(0.38 + top * 0.2, top);
      ring(0.38, 0);
    }
    for (let i = 0; i < SEGS; i++)
      for (let k = 0; k < 4; k++) {
        const n = (i + 1) % SEGS;
        faces.push([i * 4 + k, n * 4 + k, n * 4 + ((k + 1) % 4), i * 4 + ((k + 1) % 4)]);
      }
    const crown = meshObject('Crown', verts, faces, mGold, col);
    add(crown, m);
    const blobs = (name, mat, list) => {
      const v = [];
      const f = [];
      for (const [c, r] of list) {
        const s = sphereData(6, 10, (d) => d.map((x, i) => c[i] + x * r));
        f.push(...s.faces.map((q) => q.map((i) => i + v.length)));
        v.push(...s.verts);
      }
      add(meshObject(name, v, f, mat, col), m);
    };
    const round = (offset, r, z) =>
      sample((t) => t, POINTS + 1)
        .slice(0, POINTS)
        .map((t) => 2 * Math.PI * (t + offset / POINTS) - Math.PI / 2)
        .map((a) => [base[0] + r * Math.cos(a), base[1] + r * Math.sin(a), base[2] + z]);
    blobs('CrownBalls', mGold, round(0, 0.5, 0.47).map((c) => [c, 0.06]));
    blobs('CrownJewels', mRed, round(0, 0.45, 0.13).map((c) => [c, 0.055]));
  }

  // ---- rotor: two leaves for blades and a hub, on the stalk just under its eye
  {
    const hub = [0.062, 0.066, 1.88];
    const m = mount('RotorMount', hub, 'StalkPivot');
    const verts = [];
    const faces = [];
    const PITCH = 0.5;
    for (const side of [1, -1]) {
      const first = verts.length;
      const blade = sphereData(10, 18, (d) => {
        const w = Math.pow(1 - d[0] * d[0], 0.35);
        const y = d[1] * 0.15 * w;
        const z = d[2] * 0.03 * w;
        const p = [0.5 + d[0] * 0.45, y * Math.cos(PITCH) - z * Math.sin(PITCH), y * Math.sin(PITCH) + z * Math.cos(PITCH)];
        return [side * p[0], side * p[1], p[2]];
      });
      verts.push(...blade.verts);
      faces.push(...blade.faces.map((f) => f.map((i) => i + first)));
    }
    const first = verts.length;
    const boss = sphereData(8, 16, (d) => [d[0] * 0.1, d[1] * 0.1, d[2] * 0.07]);
    verts.push(...boss.verts);
    faces.push(...boss.faces.map((f) => f.map((i) => i + first)));
    const rotor = meshObject('Rotor', verts, faces, mLeaf, col);
    rotor.location = hub;
    add(rotor, m);
    // Leaning toward the camera, so the spinning disc shows.
    m.rotation_euler = [0.45, 0, 0];
  }

  // ---- shades: one pixel lens over the whole of the big eye, curved round it so it still covers
  // it as the head turns, with arms back to the head
  {
    const PX = 0.071;
    // F is frame, L lens and o a glint on the lens.
    const rows = [
      '   FFFFFFFFFFFFF   ',
      '  FLLLLLLLLLLLLLF  ',
      'FFFLLLoLoLLLLLLLFFF',
      'FFFLLoLoLLLLLoLLFFF',
      '  FLoLoLLLLLoLLLF  ',
      '  FLLoLLLLLoLLLLF  ',
      '  FLLLLLLLoLLLLLF  ',
      '  FLLLLLLLLLLLLLF  ',
      '  FLLLLLLLLLLLLLF  ',
      '   FLLLLLLLLLLLF   ',
      '   FLLLLLLLLLLLF   ',
      '    FFLLLLLLLFF    ',
      '      FFFFFFF      ',
    ];
    const DEPTH = 0.09;
    const eye = at('EyeMount');
    const m = mount('ShadesMount', [eye[0], eye[1] - 0.5, eye[2]], 'Mascot');
    const x = (c) => (c - (rows[0].length - 1) / 2) * PX;
    const z = (r) => eye[2] + ((rows.length - 1) / 2 - r) * PX;
    // Clear of the eye's front in the middle, falling back toward the sides.
    const y = (c) => eye[1] - 0.5 + 0.9 * x(c) ** 2;
    const boxes = { F: [], L: [], o: [] };
    for (let c = 0; c < rows[0].length; c++) {
      // Down each column, a run of the same pixels is one box.
      const column = rows.map((row) => row[c]).join('');
      const put = (kind, runs, depth, front) => {
        for (const { 0: run, index } of column.matchAll(runs))
          boxes[kind].push({ at: [eye[0] + x(c), y(c) + front, z(index + (run.length - 1) / 2)], size: [PX, depth, PX * run.length] });
      };
      put('F', /F+/g, DEPTH, -0.01);
      put('L', /[Lo]+/g, DEPTH, 0);
      put('o', /o+/g, 0.012, -DEPTH / 2);
    }
    const last = rows[0].length - 1;
    for (const c of [0, last]) boxes.F.push({ at: [eye[0] + x(c), y(c) + 0.2, z(2.5)], size: [PX, 0.4, PX * 2] });
    for (const [name, mat, list] of [['Shades', mShades, boxes.F], ['ShadesLens', mLens, boxes.L], ['ShadesGlint', mGlint, boxes.o]]) {
      const { verts, faces } = boxesData(list);
      add(meshObject(name, verts, faces, mat, col), m, { line: false });
    }
  }

  // ---- space suit: a helmet round the whole potato with a visor over the face, a pack on the
  // back with an aerial, and a bubble round the stalk eye. The sprouts at the sides are its arms.
  {
    const m = mount('SpaceMount', BODY_CENTER, 'Mascot');
    // The helmet and its visor are one surface, the skin swelled to clear the eye, split along
    // the visor's edge. A point on it: `th` from straight ahead, `ph` round the face.
    const GROW = [1.14, 1.45, 1.14];
    const surface = (th, ph, lift = 1) =>
      skinAt([Math.sin(th) * Math.cos(ph), -Math.cos(th), Math.sin(th) * Math.sin(ph)]).map((v, i) => v * GROW[i] * lift + BODY_CENTER[i]);
    // The visor from the front: a rounded box, a little below the body's middle to take in the smile.
    const VISOR = { half: [0.65, 0.63], drop: 0.07, power: 2.7 };
    const inVisor = ([x, , z]) =>
      Math.abs((x - BODY_CENTER[0]) / VISOR.half[0]) ** VISOR.power + Math.abs((z - BODY_CENTER[2] + VISOR.drop) / VISOR.half[1]) ** VISOR.power < 1;
    const edge = (ph) => {
      let lo = 0;
      let hi = Math.PI / 2;
      for (let i = 0; i < 30; i++) {
        const mid = (lo + hi) / 2;
        if (inVisor(surface(mid, ph))) lo = mid;
        else hi = mid;
      }
      return lo;
    };
    const SEGS = 56;
    const edges = Array.from({ length: SEGS }, (_, s) => edge((2 * Math.PI * s) / SEGS));
    // Rings of the surface between `from` and `to` (each an angle per segment).
    const band = (rings, from, to) => {
      const verts = [];
      const faces = [];
      for (let r = 0; r <= rings; r++)
        for (let s = 0; s < SEGS; s++) {
          const a = from(s);
          verts.push(surface(a + ((to(s) - a) * r) / rings, (2 * Math.PI * s) / SEGS));
        }
      for (let r = 0; r < rings; r++)
        for (let s = 0; s < SEGS; s++) {
          const n = (s + 1) % SEGS;
          faces.push([r * SEGS + s, (r + 1) * SEGS + s, (r + 1) * SEGS + n, r * SEGS + n]);
        }
      return { verts, faces };
    };
    const shell = band(16, (s) => edges[s], () => Math.PI - 0.01);
    add(meshObject('Helmet', shell.verts, shell.faces, mFluff, col), m);
    const glass = band(8, () => 0.01, (s) => edges[s]);
    // Its origin is the helmet's centre, which the viewer works out its reflections from.
    const visor = meshObject('Visor', glass.verts.map((v) => v.map((x, i) => x - BODY_CENTER[i])), glass.faces, mVisor, col);
    visor.location = BODY_CENTER;
    add(visor, m, { line: false });
    const loop = sample((t) => surface(edge(2 * Math.PI * t), 2 * Math.PI * t), SEGS + 1);
    const rim = tubeData(loop, () => 0.045, 8);
    add(meshObject('HelmetRim', rim.verts, rim.faces, mMetal, col), m);

    const pack = boxesData([{ at: [BODY_CENTER[0], 0.8, 0.84], size: [2.0, 0.42, 1.05] }]);
    add(meshObject('Backpack', pack.verts, pack.faces, mPack, col), m);
    const foot = [-0.72, 0.8, 1.3];
    const top = [-0.8, 0.8, 2.05];
    const aerial = tubeData([foot, [-0.76, 0.8, 1.7], top], () => 0.022, 8);
    add(meshObject('Antenna', aerial.verts, aerial.faces, mMetal, col), m);
    add(ellipsoid('Beacon', top, [0.075, 0.075, 0.075], mRed, { rings: 10, segs: 16, collection: col }), m);

    const eye = at('StalkTip');
    const bubbleMount = mount('BubbleMount', eye, 'StalkPivot');
    const R = 0.25;
    add(ellipsoid('Bubble', eye, [R, R, R], mBubble, { rings: 14, segs: 28, collection: col }), bubbleMount, { line: false });
    // The collar where the stalk comes in.
    const down = Vector([-0.45, 0.1, -0.88]).normalized();
    const ring = ringData(0.1, 0.1, () => 0.035, { segs: 24, sides: 8 });
    const turn = down.to_track_quat('Z', 'Y').to_matrix();
    const neck = Vector(eye).add(down.mul(R * 0.93));
    add(meshObject('BubbleRing', ring.verts.map((v) => turn.matmul(Vector(v)).add(neck).toArray()), ring.faces, mMetal, col), bubbleMount);
  }

  // ---- New Year: a party hat perched at a slant beside the stalk, and a party blower in
  // the corner of the smile
  {
    // Built standing at the origin, then leant over with its mount.
    const m = mount('PartyHatMount', [-0.25, -0.02, 1.47], 'StalkPivot');
    m.rotation_euler = [0.06, -0.42, 0];
    bpy.context.view_layer.update();
    const placed = (ob, options) => {
      ob.matrix_world = m.matrix_world.copy();
      return add(ob, m, options);
    };
    const R = 0.29;
    const H = 0.78;
    const cone = tubeData(sample((t) => [0, 0, H * t], 5), (t) => R * (1 - t) + 0.012, 28);
    placed(meshObject('PartyHat', cone.verts, cone.faces, mParty, col));
    const frill = ringData(R, R, (a) => 0.05 * (0.8 + 0.3 * Math.abs(Math.sin(6 * a))), { segs: 60, sides: 6 });
    placed(meshObject('PartyHatFrill', frill.verts, frill.faces, mGold, col));
    const pom = sphereData(8, 16, (d) => {
      const r = 0.095 * (1 + 0.16 * Math.sin(7 * Math.atan2(d[1], d[0])) * Math.sin(6 * Math.acos(d[2])));
      return [d[0] * r, d[1] * r, d[2] * r + H + 0.04];
    });
    placed(meshObject('PartyHatPom', pom.verts, pom.faces, mGold, col));
    // Spots, lying on the cone in rows, each row offset from the last.
    const spots = [];
    const slope = Math.atan2(R, H);
    for (const [row, [t, n, r]] of [[0.2, 7, 0.05], [0.45, 5, 0.045], [0.68, 4, 0.035]].entries())
      for (let i = 0; i < n; i++) {
        const a = (2 * Math.PI * (i + (row % 2) / 2)) / n - Math.PI / 2;
        const out = [Math.cos(a) * Math.cos(slope), Math.sin(a) * Math.cos(slope), Math.sin(slope)];
        const c = [Math.cos(a) * R * (1 - t), Math.sin(a) * R * (1 - t), H * t].map((v, k) => v + out[k] * 0.012);
        spots.push(disc(c, out, r, r, 0.01, [4, 10]));
      }
    const dots = joined(spots);
    placed(meshObject('PartyHatSpots', dots.verts, dots.faces, mFluff, col), { line: false });
  }
  {
    // Out to the side the orbit ring runs low on, so the two stay clear of each other, and
    // side-on, so the coil is seen as a spiral.
    const m = mount('BlowerMount', faceAt(100, 165), 'Mascot');
    m.rotation_euler = Vector([-0.84, -0.5, 0.17]).to_track_quat('X', 'Z').to_euler();
    bpy.context.view_layer.update();
    const placed = (name, { verts, faces }, mat) => {
      const ob = meshObject(name, verts, faces, mat, col);
      ob.matrix_world = m.matrix_world.copy();
      return add(ob, m);
    };
    const PIPE = 0.17;
    placed('BlowerPipe', tubeData([[-0.04, 0, 0], [0.06, 0, 0], [PIPE, 0, 0]], (t) => 0.036 + 0.022 * t, 14), mFluff);
    // The paper, blown out straight along X from the pipe's end, in bands of two colours. The
    // viewer rolls it up and unrolls it (src/lib/mascot-hero/blower.ts).
    const LENGTH = 1.0;
    const BANDS = 10;
    const RINGS = 8;
    const bands = [[], []];
    for (let b = 0; b < BANDS; b++) {
      const verts = [];
      const faces = [];
      const SIDES = 12;
      for (let r = 0; r <= RINGS; r++)
        for (let s = 0; s < SIDES; s++) {
          const a = (2 * Math.PI * s) / SIDES;
          verts.push([PIPE + (LENGTH * (b + r / RINGS)) / BANDS, 0.085 * Math.cos(a), 0.058 * Math.sin(a)]);
        }
      for (let r = 0; r < RINGS; r++)
        for (let s = 0; s < SIDES; s++) {
          const n = (s + 1) % SIDES;
          faces.push([r * SIDES + s, r * SIDES + n, (r + 1) * SIDES + n, (r + 1) * SIDES + s]);
        }
      if (b === BANDS - 1) faces.push(Array.from({ length: SIDES }, (_, s) => RINGS * SIDES + s));
      bands[b % 2].push({ verts, faces });
    }
    placed('BlowerPaperA', joined(bands[0]), mParty);
    placed('BlowerPaperB', joined(bands[1]), mGold);
  }

  // ---- biker jacket: leather round the back and sides, open on the face, with a zip down each edge,
  // wide lapels, a popped collar, a buckled belt under the smile and a sleeve on each side sprout
  {
    const m = mount('JacketMount', BODY_CENTER, 'Mascot');
    const HEM = 0.07;
    const MID = 0.04;
    /** A point on the cloth at height `z`, `a` round from straight ahead. It hangs straight below the belly. */
    const cloth = (z, a, lift = 0) => {
      const dz = Math.max(z, 0.4) - BODY_CENTER[2];
      let lo = 0;
      let hi = 2;
      for (let i = 0; i < 26; i++) {
        const mid = (lo + hi) / 2;
        const p = [Math.sin(a) * mid, -Math.cos(a) * mid, dz];
        const len = Math.hypot(...p);
        if (Math.hypot(...skinAt(p.map((v) => v / len))) > len) lo = mid;
        else hi = mid;
      }
      const r = lo * 1.07 + 0.035 + lift - 0.05 * Math.max(0, (0.25 - z) / 0.18);
      return [BODY_CENTER[0] + Math.sin(a) * r, BODY_CENTER[1] - Math.cos(a) * r, z];
    };
    // How far the opening reaches either side of the middle: shut at the hem, then a wide U.
    const half = (z) => (z < 0.18 ? 0 : 0.6 * Math.min(1, (z - 0.18) / 0.4) ** 0.34);
    const edge = (z, side) => {
      let lo = 0;
      let hi = Math.PI / 2;
      for (let i = 0; i < 24; i++) {
        const mid = (lo + hi) / 2;
        if (Math.abs(cloth(z, side * mid)[0] - MID) * (side * (cloth(z, side * mid)[0] - MID) < 0 ? 0 : 1) < half(z)) lo = mid;
        else hi = mid;
      }
      return side * lo;
    };
    const top = (t) => 1.14 + 0.24 * Math.sin(Math.PI * t) ** 0.7;
    const COLS = 40;
    const ROWS = 18;
    // `t` runs round the back from one side of the opening to the other, `v` from hem to collar.
    const at = (t, v, lift) => {
      const z = HEM + (top(t) - HEM) * v;
      const a = edge(z, 1);
      const b = edge(z, -1) + 2 * Math.PI;
      return cloth(z, a + (b - a) * t, lift);
    };
    const verts = [];
    const faces = [];
    for (let c = 0; c <= COLS; c++) for (let r = 0; r <= ROWS; r++) verts.push(at(c / COLS, r / ROWS, 0));
    for (let c = 0; c < COLS; c++)
      for (let r = 0; r < ROWS; r++) {
        const v = c * (ROWS + 1) + r;
        faces.push([v, v + ROWS + 1, v + ROWS + 2, v + 1]);
      }
    // The belt closes off the hem.
    const RIM = 56;
    const band = { verts: [], faces: [] };
    for (let i = 0; i < RIM; i++) {
      const a = (2 * Math.PI * i) / RIM;
      const c = cloth(HEM + 0.045, a);
      for (let k = 0; k < 10; k++) {
        const b = (2 * Math.PI * k) / 10;
        const out = 0.035 * Math.cos(b);
        band.verts.push([c[0] + Math.sin(a) * out, c[1] - Math.cos(a) * out, c[2] + 0.06 * Math.sin(b)]);
        const n = (i + 1) % RIM;
        band.faces.push([i * 10 + k, n * 10 + k, n * 10 + ((k + 1) % 10), i * 10 + ((k + 1) % 10)]);
      }
    }
    const shell = joined([{ verts, faces }, band]);
    add(meshObject('Jacket', shell.verts, shell.faces, mLeather, col), m);

    /** `n` points evenly spaced along a path. */
    const even = (path, n) => {
      const far = [0];
      for (let i = 1; i < path.length; i++) far.push(far[i - 1] + Math.hypot(...path[i].map((v, k) => v - path[i - 1][k])));
      let i = 1;
      return sample((t) => {
        const d = t * far.at(-1);
        while (i < path.length - 1 && far[i] < d) i++;
        const w = (d - far[i - 1]) / (far[i] - far[i - 1]);
        return path[i].map((v, k) => path[i - 1][k] + (v - path[i - 1][k]) * w);
      }, n);
    };
    // A point on the leather by height, and by how far round it is from the opening's edge.
    const by = (z, side, off, lift = 0) => cloth(z, edge(z, side) + side * off, lift);

    // The zip, open: teeth all down both sides of the opening. The collar stands above the shoulders.
    const teeth = (path, r = 0.017) => tubeData(even(path, 5 * path.length), (t) => r * (1 + 0.3 * Math.sin(t * path.length * 7.8)), 6);
    // From one lapel round the back of the neck to the other, thickest behind.
    const collar = tubeData(even(sample((t) => at(t, 1, 0.012), 60), 64), (t) => 0.062 + 0.02 * Math.sin(Math.PI * t), 10);

    // A flap of leather lying on the jacket: `edges` gives its two edges at each height, top first.
    const flap = (side, edges, lift = 0.05) => {
      const ACROSS = 6;
      const v = [];
      const f = [];
      for (const [z, a, b] of edges)
        for (const up of [lift, -0.01]) for (let c = 0; c <= ACROSS; c++) v.push(by(z, side, a + ((b - a) * c) / ACROSS, up));
      const W = 2 * (ACROSS + 1);
      // Round each row: along the front, then back along the underside.
      const ring = (row, k) => row * W + (k <= ACROSS ? k : W - 1 - (k - ACROSS - 1));
      for (let r = 0; r + 1 < edges.length; r++)
        for (let k = 0; k < W; k++) {
          const q = [ring(r, k), ring(r, (k + 1) % W), ring(r + 1, (k + 1) % W), ring(r + 1, k)];
          f.push(side > 0 ? q.reverse() : q);
        }
      const end = (r) => Array.from({ length: W }, (_, k) => ring(r, k));
      f.push(side > 0 ? end(0) : end(0).reverse(), side > 0 ? end(edges.length - 1).reverse() : end(edges.length - 1));
      return { verts: v, faces: f };
    };
    const spread = (stops, count) =>
      sample((t) => {
        const z = stops[0][0] + (stops.at(-1)[0] - stops[0][0]) * t;
        let i = 1;
        while (i < stops.length - 1 && stops[i][0] > z) i++;
        const w = (stops[i - 1][0] - z) / (stops[i - 1][0] - stops[i][0]);
        return [z, stops[i - 1][1] + (stops[i][1] - stops[i - 1][1]) * w, stops[i - 1][2] + (stops[i][2] - stops[i - 1][2]) * w];
      }, count);
    const flaps = [collar];
    const zips = [];
    const studs = [];
    const seams = [];
    const thread = (path) => tubeData(path, () => 0.0085, 5);
    const stud = (z, side, off, r, lift) => {
      const c = by(z, side, off, lift);
      studs.push(disc(c, by(z, side, off, 1).map((v, i) => v - c[i]), r, r, r * 0.6, [5, 12]));
    };
    for (const side of [1, -1]) {
      // The collar's point, then under the notch the lapel, wide at its own point and tapering away.
      flaps.push(flap(side, spread([[1.15, 0.0, 0.3], [1.0, 0.0, 0.42], [0.95, 0.0, 0.16]], 8), 0.065));
      flaps.push(flap(side, spread([[0.96, 0.0, 0.2], [0.87, 0.0, 0.56], [0.62, 0.0, 0.25], [0.4, 0.0, 0.03]], 16)));
      stud(1.015, side, 0.31, 0.02, 0.068);
      stud(0.875, side, 0.46, 0.02, 0.055);
      zips.push(teeth(sample((t) => by(1.08 - 0.88 * t, side, -0.015, 0.02), 26)));
      // A slanted pocket zip, and the seams.
      zips.push(teeth(sample((t) => by(0.6 - 0.2 * t, side, 0.42 + 0.2 * t, 0.006), 8), 0.015));
      stud(0.6, side, 0.42, 0.024, 0.012);
      seams.push(thread(sample((t) => by(1.0 - 0.76 * t, side, 0.85, 0.004), 24)));
      // Stitching just inside the lapel's edge.
      seams.push(thread([[0.945, 0.17], [0.88, 0.47], [0.75, 0.33], [0.62, 0.2], [0.5, 0.1]].map(([z, off]) => by(z, side, off, 0.054))));
      // The shoulder strap.
      flaps.push(flap(side, spread([[1.12, 0.62, 0.86], [0.99, 0.66, 0.84]], 4), 0.04));
      stud(1.015, side, 0.75, 0.02, 0.045);
    }
    const lapels = joined(flaps);
    add(meshObject('JacketLapels', lapels.verts, lapels.faces, mLapel, col), m);

    // The belt's buckle, a little off the middle, and its studs.
    const buckleAt = 0.12;
    const belt = (a, z, lift = 0.04) => cloth(z, a, lift);
    const frame = [[-0.12, 0.055], [-0.12, 0.175], [0.12, 0.175], [0.12, 0.055], [-0.12, 0.055], [-0.12, 0.175]].map(([a, z]) => belt(buckleAt + a, z, 0.05));
    zips.push(tubeData(frame, () => 0.017, 6), tubeData([belt(buckleAt - 0.02, 0.115, 0.055), belt(buckleAt + 0.13, 0.115, 0.06)], () => 0.012, 6));
    for (const a of [-0.55, -0.35, 0.45, 0.65]) {
      const c = belt(a, 0.115);
      studs.push(disc(c, belt(a, 0.115, 1).map((v, i) => v - c[i]), 0.02, 0.02, 0.012, [5, 12]));
    }
    seams.push(thread(sample((t) => cloth(0.2, 0.1 + (2 * Math.PI - 0.2) * t, 0.004), 60)));
    for (const [name, mat, pieces, line] of [['JacketSeams', mSeam, seams, false], ['JacketZips', mMetal, zips, true], ['JacketStuds', mMetal, studs, true]]) {
      const all = joined(pieces);
      add(meshObject(name, all.verts, all.faces, mat, col), m, { line });
    }

    for (const i of [2, 3]) {
      const s = SPROUTS[i];
      const pts = [svg(...s.from, s.depth[0]), svg(...s.c1, s.depth[1]), svg(...s.c2, s.depth[1]), svg(...s.to, s.depth[1])];
      const sleeve = mount(`Sleeve${i}`, pts[0], `LeafPivot${i}`);
      const arm = tubeData(sample((t) => bezier(...pts, t * 0.88), 20), (t) => 0.15 - 0.05 * t, 16);
      add(meshObject(`SleeveArm${i}`, arm.verts, arm.faces, mLeather, col), sleeve);
      const zip = tubeData(sample((t) => bezier(...pts, 0.7 + 0.05 * t), 4), () => 0.117, 16);
      add(meshObject(`SleeveZip${i}`, zip.verts, zip.faces, mMetal, col), sleeve);
    }
  }

  // ---- snowman: the potato is its head, shrunk by the viewer, on a snowball under it. So all of this
  // is built that much too big, and the snowball reaches far below the ground.
  {
    const mSnow = toonMaterial('Snow', COLORS.snow, { shadow: 0.88 });
    const mCarrot = toonMaterial('Carrot', COLORS.carrot);
    const mTwig = toonMaterial('Twig', COLORS.twig);
    const mCoal = toonMaterial('Ink', COLORS.ink, { shadow: 1 });

    // The snowball, hand rolled, so not quite round.
    const lumps = lumpField(11, 26, 0.03);
    const MIDDLE = [BODY_CENTER[0], 0.03, -0.78];
    const RADII = [1.2, 1.05, 0.94];
    const onBall = (d, lift = 0) => {
      const k = 1 + lumps(d);
      return d.map((v, i) => MIDDLE[i] + v * (RADII[i] * k + lift));
    };
    const inBall = (p) => {
      const v = p.map((x, i) => (x - MIDDLE[i]) / RADII[i]);
      const r = Math.hypot(...v);
      return r < 1 + lumps(v.map((x) => x / r));
    };
    // The ink line where a part sinks into another: its own outline is hidden inside there.
    // `path(a, t)` is a line on the part's surface at angle `a`, from buried (t = 0) to clear (1).
    const seam = (path, buried, segs = 24) =>
      sample((s) => {
        const a = 2 * Math.PI * s;
        const STEPS = 40;
        let k = STEPS;
        while (k > 0 && !buried(path(a, k / STEPS))) k--;
        let lo = k / STEPS;
        let hi = Math.min(1, (k + 1) / STEPS);
        for (let i = 0; i < 20; i++) {
          const mid = (lo + hi) / 2;
          if (buried(path(a, mid))) lo = mid;
          else hi = mid;
        }
        return path(a, hi);
      }, segs + 1);
    const addSeam = (name, loop, r, parent) => {
      const { verts, faces } = tubeData(loop, () => r, 6);
      add(meshObject(name, verts, faces, mCoal, col), parent, { line: false });
    };
    /** Two directions square to `d`, to go round it by. */
    const round = (d) => {
      const u = Vector([0, 0, 1]).cross(d).normalized();
      const v = d.cross(u);
      return (a) => u.mul(Math.cos(a)).add(v.mul(Math.sin(a)));
    };
    /** The way out of the ball's middle, `a` round from straight ahead and `up` from level. */
    const toward = (a, up) => [Math.sin(a) * Math.cos(up), -Math.cos(a) * Math.cos(up), Math.sin(up)];
    const m = mount('SnowMount', [MIDDLE[0], MIDDLE[1], MIDDLE[2] - RADII[2]], 'Mascot');
    const ball = sphereData(24, 48, (d) => onBall(d));
    add(meshObject('SnowBall', ball.verts, ball.faces, mSnow, col), m);
    const coal = joined([0.42, 0.08, -0.26].map((up, i) => disc(onBall(toward(-0.04 + 0.05 * (i % 2), up)), toward(0, up), 0.09, 0.085, 0.05, [6, 9])));
    add(meshObject('SnowButtons', coal.verts, coal.faces, mCoal, col), m, { line: false });

    // Twigs for arms, each with two fingers off its end.
    for (const [i, side] of [-1, 1].entries()) {
      const root = onBall(toward(side * 1.45, 0.42), -0.22);
      const to = (x, y, z) => [root[0] + side * x, root[1] + y, root[2] + z];
      const twig = (points, r) => tubeData(points, (t) => r * (1 - 0.45 * t), 8);
      const arm = joined([
        twig([root, to(0.3, -0.06, 0.13), to(0.52, -0.1, 0.34), to(0.86, -0.14, 0.52)], 0.05),
        twig([to(0.52, -0.1, 0.34), to(0.56, -0.12, 0.52), to(0.54, -0.14, 0.68)], 0.036),
        twig([to(0.64, -0.11, 0.4), to(0.8, -0.13, 0.4), to(0.95, -0.14, 0.32)], 0.034),
      ]);
      const along = Vector([side * 0.3, -0.06, 0.13]);
      const about = round(along.normalized());
      const loop = seam((a, t) => Vector(root).add(along.mul(t)).add(about(a).mul(0.05 * (1 - 0.15 * t))).toArray(), inBall, 16);
      // It waves about where it leaves the snow.
      const shoulder = [0, 1, 2].map((k) => loop.slice(1).reduce((sum, p) => sum + p[k], 0) / (loop.length - 1));
      const m = mount(`TwigMount${i}`, shoulder, 'Mascot');
      add(meshObject(`Twig${i}`, arm.verts, arm.faces, mTwig, col), m);
      addSeam(`TwigSeam${i}`, loop, 0.024, m);
    }

    // The scarf: a roll of wool where the head sits on the ball, and an end hanging down the front.
    const NECK = [BODY_CENTER[0] - 0.02, 0.02, 0.05];
    const scarf = mount('ScarfMount', NECK, 'Mascot');
    const thick = (a) => 0.15 + 0.012 * Math.sin(5 * a);
    const roll = ringData(0.6, 0.55, thick, { segs: 48, sides: 10 });
    // Round the roll's underside, from its bottom to its outer edge.
    const under = (a, t) => {
      const b = ((t - 1) * Math.PI) / 2;
      const out = thick(a) * Math.cos(b);
      return [NECK[0] + (0.6 + out) * Math.cos(a), NECK[1] + (0.55 + out) * Math.sin(a), NECK[2] + thick(a) * Math.sin(b)];
    };
    addSeam('ScarfSeam', seam(under, inBall, 48), 0.022, scarf);
    const HANG = 0.62;
    /** A point on the hanging end: `t` down it, `w` across it (-1 to 1), `lift` off the ball. */
    const hang = (t, w, lift) => onBall(toward(HANG + 0.1 * t + w * (0.13 + 0.03 * t), 0.86 - 0.78 * t), lift);
    const ACROSS = 6;
    const DOWN = 12;
    const end = { verts: [], faces: [] };
    const W = 2 * (ACROSS + 1);
    for (let r = 0; r <= DOWN; r++) {
      const bulge = (c) => 0.052 + 0.045 * (1 - (2 * (c / ACROSS) - 1) ** 2);
      for (let c = 0; c <= ACROSS; c++) end.verts.push(hang(r / DOWN, (2 * c) / ACROSS - 1, bulge(c)));
      // Clear of the snow by its outline's width, or the snow would hide the outline beside it.
      for (let c = ACROSS; c >= 0; c--) end.verts.push(hang(r / DOWN, (2 * c) / ACROSS - 1, 0.032));
    }
    for (let r = 0; r < DOWN; r++)
      for (let k = 0; k < W; k++) {
        const n = (k + 1) % W;
        end.faces.push([r * W + k, (r + 1) * W + k, (r + 1) * W + n, r * W + n]);
      }
    end.faces.push(Array.from({ length: W }, (_, k) => k), Array.from({ length: W }, (_, k) => (DOWN + 1) * W - 1 - k));
    const wool = joined([{ verts: roll.verts.map((v) => v.map((x, i) => x + NECK[i])), faces: roll.faces }, end]);
    add(meshObject('Scarf', wool.verts, wool.faces, mRed, col), scarf);
    // Stripes across the end, and its fringe.
    const across = (t, r) => tubeData(sample((w) => hang(t, 2 * w - 1, 0.055 + 0.045 * (1 - (2 * w - 1) ** 2)), 9), () => r, 8);
    const fringe = [-0.8, -0.4, 0, 0.4, 0.8].map((w) => tubeData([hang(0.98, w, 0.045), hang(1.06, w, 0.05), hang(1.15, w * 1.06, 0.045)], () => 0.03, 6));
    const trim = joined([across(0.66, 0.026), across(0.8, 0.026), ...fringe]);
    add(meshObject('ScarfFringe', trim.verts, trim.faces, mGold, col), scarf);

    // The carrot, between the eye and the smile, pointing off to one side so it shows from the front.
    const nose = faceAt(126, 152, -0.03);
    const BURIED = 0.14;
    const point = Vector([0.62, -0.78, -0.05]).normalized();
    /** Its middle line and its thickness, `t` from the end inside the head to the tip. */
    const axis = (t) => Vector(nose).add(point.mul((0.44 + BURIED) * t - BURIED));
    const girth = (t) => {
      const out = Math.min(1, Math.max(0, ((0.44 + BURIED) * t - BURIED) / 0.44));
      return 0.088 * (1 - out) ** 0.75 * (1 + 0.05 * Math.sin(out * 26)) + 0.01;
    };
    const carrot = tubeData(
      sample((t) => axis(t).toArray(), 24),
      girth,
      20,
    );
    const face = mount('CarrotMount', nose, 'Mascot');
    add(meshObject('Carrot', carrot.verts, carrot.faces, mCarrot, col), face);
    // It sits half on the snow and half on the big eye.
    const eye = at('EyeMount');
    const inFace = (p) => {
      const d = p.map((v, i) => v - BODY_CENTER[i]);
      const r = Math.hypot(...d);
      return r < Math.hypot(...skinAt(d.map((v) => v / r))) || Math.hypot(...p.map((v, i) => v - eye[i])) < 0.42;
    };
    const about = round(point);
    addSeam('CarrotSeam', seam((a, t) => axis(t).add(about(a).mul(girth(t))).toArray(), inFace, 32), 0.034, face);

    // The top hat: the stalk comes up through it, so its eye looks out over the top.
    const hat = mount('TopHatMount', [0.05, 0.02, 1.46], 'StalkPivot');
    hat.rotation_euler = [0.04, 0.07, 0];
    bpy.context.view_layer.update();
    const worn = (name, { verts, faces }, mat, options) => {
      const ob = meshObject(name, verts, faces, mat, col);
      ob.matrix_world = hat.matrix_world.copy();
      return add(ob, hat, options);
    };
    const BRIM = -0.08;
    worn('TopHat', latheData([[0.0, BRIM], [0.5, BRIM], [0.56, BRIM + 0.02], [0.58, 0], [0.56, 0.065], [0.5, 0.075], [0.4, 0.08], [0.375, 0.1], [0.37, 0.3], [0.395, 0.48], [0.39, 0.51], [0.36, 0.525], [0.0, 0.53]]), mLeather);
    worn('TopHatBand', latheData([[0.37, 0.09], [0.395, 0.095], [0.395, 0.2], [0.37, 0.205]]), mRed);
    // The ink line under the brim runs along its edge, not where it meets the head: the hat sways.
    const edge = ringData(0.54, 0.54, () => 0.03, { segs: 48, sides: 6 });
    worn('TopHatSeam', { verts: edge.verts.map(([x, y, z]) => [x, y, z + BRIM]), faces: edge.faces }, mCoal, { line: false });
  }

  // ---- a regular potato: the marks on its skin. They hang under the body itself, which the
  // viewer squashes into the potato, and surface through the skin as they scale up.
  {
    const rand = rng(5);
    const eyes = [];
    const specks = [];
    for (let i = 0; i < 54; i++) {
      // Evenly spread (a Fibonacci sphere), then nudged.
      const z = 1 - (2 * (i + 0.5)) / 54;
      const ph = i * Math.PI * (3 - Math.sqrt(5)) + (rand() - 0.5) * 0.5;
      const r = Math.sqrt(1 - z * z);
      const d = [r * Math.cos(ph), r * Math.sin(ph), z];
      const p = skinAt(d);
      if (i % 6 === 2) eyes.push(disc(p, d, 0.075, 0.026, 0.014));
      else specks.push(disc(p, d, 0.01 + rand() * 0.012, 0.01 + rand() * 0.01, 0.008, [3, 6]));
    }
    const m = part('Body');
    const { verts, faces } = joined([...eyes, ...specks]);
    const marks = meshObject('SpudMarks', verts, faces, mMark, col);
    marks.location = BODY_CENTER;
    add(marks, m, { line: false });
  }

  return names;
}
