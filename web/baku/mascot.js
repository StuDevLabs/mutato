// Builds the Mutato mascot into a collection. See potato.js for the coordinate mapping.
//
// Hierarchy (names are what the web viewer looks up):
//   Mascot (empty, at the ground under the body; the wobble pivot)
//     Body            shape keys: Boxy, Spiky
//     CheekL, CheekR  shape keys: Boxy, Spiky
//     Smile           shape keys: Frown, Boxy, Spiky
//     EyeMount (empty at the eye's centre) -> Eye, EyeRim (shape key: Boxy), Pupil, Glint
//     MutantEyeMount -> MutantEye, MutantRim, MutantPupil, MutantGlint
//       (hidden by the viewer until a mutation grows them)
//     StalkPivot (empty at the stalk's root) -> Stalk (shape key: Droop),
//       StalkTip (empty at the stalk eye's centre) -> StalkEye, StalkPupil, StalkGlint,
//       StalkTipDroop (empty: where StalkTip goes when the stalk droops)
//     LeafPivot0..3 (empties at each sprout's root) -> Sprout<i>, Leaf<i>
//     <empty>_Boxy, <empty>_Spiky beside EyeMount, MutantEyeMount, StalkPivot
//       and each LeafPivot: where that empty goes at the key's full strength
//     Ring, Dot0..3
//     the props' empties, which props.js adds
//
// Eyes are spheres sunk into the body. Each pupil and glint is a patch of its eyeball's surface
// with its origin at the eyeball's centre, so turning it about its origin moves it over the eye.
//
// Everything on the body moves with it when a body key is set, so nothing floats: the skin
// parts by their own shape keys, the rigid parts by blending their empty toward its markers.
// setKey() does both.

import bpy from 'bpy';
import { Vector } from 'mathutils';
import {
  COLORS,
  svg,
  toonMaterial,
  addOutline,
  meshObject,
  sphereData,
  ellipsoid,
  bezier,
  tubeData,
  sample,
  lumpField,
  capData,
} from './potato.js';

export const BODY_CENTER = svg(125, 114);
// How far the body reaches toward and away from the camera, from its centre.
const BODY_DEPTH = 0.64;
// The flat mascot's body outline (src/components/Mascot.astro), in SVG units.
const BODY_OUTLINE = [
  [[52, 128], [40, 84], [68, 46], [122, 42]],
  [[122, 42], [166, 39], [202, 66], [198, 116]],
  [[198, 116], [195, 158], [156, 190], [108, 186]],
  [[108, 186], [70, 183], [62, 164], [52, 128]],
];
// The Boxy key's box: half-extents, and how square it is (a superellipsoid exponent; higher is
// flatter faces and tighter edges). Its front face sits back from the potato's front, where the
// skin met the eye's rim, so the eye still stands proud of it.
const BOX = { half: [0.8, 0.56, 0.8], power: 16 };

const roleOf = (ob) => ob.name.replace(/\.\d+$/, '');

export const BODY_KEYS = ['Boxy', 'Spiky'];

export function empty(name, location, parent, collection, roles) {
  const ob = bpy.data.objects.new(name, null);
  if (roles) roles[name] = ob.name;
  ob.empty_display_size = 0.15;
  ob.location = location;
  collection.objects.link(ob);
  // `location` is a world position.
  if (parent) parentKeep(ob, parent);
  return ob;
}

export function parentKeep(child, parent) {
  // Re-parent without moving: the child's local transform becomes relative to the parent.
  bpy.context.view_layer.update();
  const world = child.matrix_world.copy();
  child.parent = parent;
  child.matrix_world = world;
}

// The outline's distance from the body's centre in each direction across the front (x, z),
// tabulated: a ray from the centre against the outline sampled as a polygon.
function outlineReach(steps = 1024) {
  const pts = BODY_OUTLINE.flatMap((seg) =>
    sample((t) => bezier(...seg.map(([x, y]) => svg(x, y)), t), 64).map((p) => [p[0] - BODY_CENTER[0], p[2] - BODY_CENTER[2]]),
  );
  const table = new Float64Array(steps);
  for (let i = 0; i < steps; i++) {
    const a = (2 * Math.PI * i) / steps;
    const dx = Math.cos(a);
    const dz = Math.sin(a);
    let best = 0;
    for (let j = 0; j < pts.length; j++) {
      const [ax, az] = pts[j];
      const [bx, bz] = pts[(j + 1) % pts.length];
      // Solve centre + t*(dx, dz) = a + u*(b - a) for t >= 0, 0 <= u <= 1.
      const ex = bx - ax;
      const ez = bz - az;
      const den = dx * ez - dz * ex;
      if (Math.abs(den) < 1e-12) continue;
      const t = (ax * ez - az * ex) / den;
      const u = (ax * dz - az * dx) / den;
      if (t > 0 && u >= 0 && u <= 1) best = Math.max(best, t);
    }
    table[i] = best;
  }
  return (a) => {
    const f = ((a / (2 * Math.PI)) * steps + steps) % steps;
    const i = Math.floor(f);
    const w = f - i;
    return table[i] * (1 - w) + table[(i + 1) % steps] * w;
  };
}

// The body: from the front, exactly the flat mascot's outline; front to back, rounded, like a
// pebble. Each slice through the centre is an ellipse whose half-width is the outline's reach
// that way and whose half-depth is BODY_DEPTH, with gently knobbly skin on top.
function bodyRadius(lumps) {
  const reach = outlineReach();
  return (d) => {
    const h = Math.hypot(d[0], d[2]);
    const across = h > 1e-9 ? reach(Math.atan2(d[2], d[0])) : 1;
    const r = (1 / Math.hypot(h / across, d[1] / BODY_DEPTH)) * (1 + lumps(d));
    return [d[0] * r, d[1] * r, d[2] * r];
  };
}

// Point on the body's front surface at SVG (x, y): march a ray in from the camera side, then
// bisect the crossing against the body's radius function. The normal is taken from neighbours.
let surfaceRadius = null;
/** The skin in a direction from the body's centre, relative to it. After buildMascot. */
export const skinAt = (dir) => surfaceRadius(dir);
/** The point on the front of the skin at SVG (x, y), `lift` proud of it. After buildMascot. */
export const faceAt = (x, y, lift = 0) => frontSurface(null, x, y, lift).point.toArray();
function inside(local) {
  const len = local.length;
  if (len === 0) return true;
  const d = [local.x / len, local.y / len, local.z / len];
  return len <= Vector(surfaceRadius(d)).length;
}
function hitAt(lx, lz) {
  let lo = -3;
  let hi = 0;
  if (!inside(Vector([lx, hi, lz]))) return null;
  for (let i = 0; i < 40; i++) {
    const mid = (lo + hi) / 2;
    if (inside(Vector([lx, mid, lz]))) hi = mid;
    else lo = mid;
  }
  return Vector([lx, hi, lz]);
}
function frontSurface(_body, x, y, lift = 0) {
  const p = svg(x, y);
  const lx = p[0] - BODY_CENTER[0];
  const lz = p[2] - BODY_CENTER[2];
  const h = 0.01;
  const c = hitAt(lx, lz);
  const ax = hitAt(lx + h, lz);
  const az = hitAt(lx, lz + h);
  if (!c || !ax || !az) throw new Error(`no body surface at svg (${x}, ${y})`);
  const normal = ax.sub(c).cross(az.sub(c)).normalized();
  const n = normal.y > 0 ? normal.mul(-1) : normal;
  const world = c.add(Vector(BODY_CENTER));
  return { point: world.add(n.mul(lift)), normal: n };
}

/** The leafy sprouts, as SVG points: each stem a curve from the body to its leaf's base. */
export const SPROUTS = [
  { from: [96, 44], c1: [88, 20], c2: [74, 12], to: [60, 16], depth: [0.05, 0.18], tip: [34, 24] },
  { from: [150, 50], c1: [160, 30], c2: [178, 26], to: [190, 32], depth: [0.05, 0.1], tip: [214, 40] },
  { from: [62, 96], c1: [40, 90], c2: [28, 96], to: [24, 108], depth: [0.05, 0.12], tip: [8, 122] },
  { from: [196, 118], c1: [214, 112], c2: [222, 122], to: [220, 134], depth: [0.05, 0.08], tip: [228, 150] },
];

export function buildMascot({ collectionName = 'Mascot', outline = true } = {}) {
  const scene = bpy.context.scene;
  let col = bpy.data.collections.get(collectionName);
  if (!col) {
    col = bpy.data.collections.new(collectionName);
    scene.collection.children.link(col);
  }

  const mBody = toonMaterial('Potato', COLORS.body);
  const mInk = toonMaterial('Ink', COLORS.ink, { shadow: 1 });
  const mWhite = toonMaterial('EyeWhite', COLORS.white, { shadow: 0.88 });
  const mLeaf = toonMaterial('Leaf', COLORS.leaf);
  const mStem = toonMaterial('Stem', COLORS.stem);
  const mCheek = toonMaterial('Cheek', COLORS.cheek, { shadow: 1 });

  const roles = {};
  const root = empty('Mascot', [BODY_CENTER[0], 0, 0], null, col, roles);
  const parts = [];
  const add = (ob, { line = true, parent = root, thickness } = {}) => {
    parts.push(ob);
    roles[roleOf(ob)] = ob.name;
    parentKeep(ob, parent);
    if (outline && line) addOutline(ob, thickness);
    return ob;
  };

  // ---- body, with its mutations as shape keys
  const lumps = lumpField(7, 34, 0.022);
  surfaceRadius = bodyRadius(lumps);
  const { verts, faces } = sphereData(40, 80, surfaceRadius);
  const body = meshObject('Body', verts, faces, mBody, col);
  body.location = BODY_CENTER;
  bpy.context.view_layer.update();

  body.shape_key_add({ name: 'Basis', from_mix: false });
  // Each key's offset at every body vertex (body space). The keys are written at the end, once
  // the skin around each eye has been made to move with its eye (see `socket`).
  const bodyOffsets = {};
  const keyFrom = (name, fn) => {
    const off = new Float32Array(verts.length * 3);
    verts.forEach((v, i) => {
      const moved = fn(v, i);
      for (let k = 0; k < 3; k++) off[i * 3 + k] = moved[k] - v[k];
    });
    bodyOffsets[name] = off;
  };
  // A box: each vertex slides along its direction from the centre onto a rounded box's surface.
  const boxReach = (d) => Math.pow(d.reduce((sum, di, i) => sum + Math.pow(Math.abs(di / BOX.half[i]), BOX.power), 0), -1 / BOX.power);
  keyFrom('Boxy', ([x, y, z]) => {
    const r = Math.hypot(x, y, z);
    const k = boxReach([x / r, y / r, z / r]) / r;
    return [x * k, y * k, z * k];
  });
  // The smile and cheeks on the box: straight back (or forward) by the gap between the skin in
  // front of them and the box's flat front, so they lie on that face, as drawn on the potato.
  const boxyOffset = (q) => {
    const skin = hitAt(q[0], q[2]);
    return [0, skin ? -BOX.half[1] - skin.y : 0, 0];
  };
  add(body);

  // Spikes: cones pushed out of the skin all over, except across the face and where the stalk
  // and sprouts grow (`clear`: world points to keep away from). Built once those are placed.
  // `clear` is [world point, radians] pairs.
  const SPIKE = { count: 24, height: 0.64, width: 0.3, faceClear: 1.0, rootClear: 0.42, mouthClear: 0.8 };
  const spikyFrom = (clear) => {
    const front = [0, -1, 0];
    const away = clear.map(([p, ang]) => [Vector([p[0] - BODY_CENTER[0], p[1] - BODY_CENTER[1], p[2] - BODY_CENTER[2]]).normalized().toArray(), ang]);
    const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    const tips = [];
    // Evenly spread directions (a Fibonacci sphere), minus the kept-clear ones.
    for (let i = 0; i < SPIKE.count; i++) {
      const z = 1 - (2 * (i + 0.5)) / SPIKE.count;
      const ph = i * Math.PI * (3 - Math.sqrt(5));
      const r = Math.sqrt(1 - z * z);
      const d = [r * Math.cos(ph), r * Math.sin(ph), z];
      if (Math.acos(dot(d, front)) < SPIKE.faceClear) continue;
      if (away.some(([a, ang]) => Math.acos(Math.min(1, dot(d, a))) < ang)) continue;
      // Aim at the nearest vertex, so every spike ends in a sharp point rather than a clipped facet.
      const near = verts.reduce((best, v) => {
        const r = Math.hypot(v[0], v[1], v[2]);
        const c = (v[0] * d[0] + v[1] * d[1] + v[2] * d[2]) / r;
        return c > best.c ? { c, dir: [v[0] / r, v[1] / r, v[2] / r] } : best;
      }, { c: -2, dir: d });
      tips.push(near.dir);
    }
    keyFrom('Spiky', ([x, y, z]) => {
      const r = Math.hypot(x, y, z);
      const d = [x / r, y / r, z / r];
      let push = 0;
      for (const t of tips) {
        const ang = Math.acos(Math.min(1, dot(d, t)));
        if (ang < SPIKE.width) push = Math.max(push, SPIKE.height * Math.pow(1 - ang / SPIKE.width, 1.15));
      }
      return [x + d[0] * push, y + d[1] * push, z + d[2] * push];
    });
  };

  // The body keys' offset at a world point: inverse-distance blend of the nearest few vertices.
  const bodyOffset = (name, p) => {
    const off = bodyOffsets[name];
    const q = [p[0] - BODY_CENTER[0], p[1] - BODY_CENTER[1], p[2] - BODY_CENTER[2]];
    const best = [];
    for (let i = 0; i < verts.length; i++) {
      const v = verts[i];
      const d = (v[0] - q[0]) ** 2 + (v[1] - q[1]) ** 2 + (v[2] - q[2]) ** 2;
      if (best.length < 4 || d < best[3][0]) {
        best.push([d, i]);
        best.sort((a, b) => a[0] - b[0]);
        if (best.length > 4) best.pop();
      }
    }
    const out = [0, 0, 0];
    let wsum = 0;
    for (const [d, i] of best) {
      const w = 1 / (Math.sqrt(d) + 1e-4);
      wsum += w;
      for (let k = 0; k < 3; k++) out[k] += off[i * 3 + k] * w;
    }
    return out.map((x) => x / wsum);
  };
  // Parts lying on the skin (smile, cheeks) get the body keys too, each vertex moving with the
  // surface nearest to it. Runs once everything is parented, so the world matrices are final.
  const followers = [];
  const follow = (ob) => followers.push(ob);
  // Rigid parts (eyes, stalk, sprouts) hang under an empty that moves as one piece with the
  // surface at `anchor`. A marker empty `<empty>_<key>` beside it marks where it goes at each
  // key's full strength, and a viewer blends it there. Shape keys on these would be wrong: a
  // pupil turns about its own origin, which a shape key does not move.
  // `fixed` gives a key's offset outright instead (the eye on the box's flat face).
  const riders = [];
  const ride = (ob, anchor, fixed = {}) => riders.push([ob, anchor.toArray(), fixed]);
  // An eye moves as one piece, so the skin around it must too, or the skin slides over the eye.
  // Inside `inner` of `center` the skin takes the offset at `anchor`; it blends back by `outer`.
  // Only for the keys listed: the box keeps its faces flat and sets the eye into the front one.
  const sockets = [];
  const socket = (center, inner, outer, anchor, keys) => sockets.push({ center: center.toArray(), inner, outer, anchor: anchor.toArray(), keys });
  const applyFollowers = () => {
    spikyFrom([...riders.map(([, anchor]) => [anchor, SPIKE.rootClear]), [mouthAt, SPIKE.mouthClear]]);
    for (const name of BODY_KEYS) {
      const raw = bodyOffsets[name];
      const off = Float32Array.from(raw);
      for (const s of sockets.filter((s) => s.keys.includes(name))) {
        const a = bodyOffset(name, s.anchor);
        verts.forEach((v, i) => {
          const d = Math.hypot(v[0] + BODY_CENTER[0] - s.center[0], v[1] + BODY_CENTER[1] - s.center[1], v[2] + BODY_CENTER[2] - s.center[2]);
          const t = Math.min(1, Math.max(0, (s.outer - d) / (s.outer - s.inner)));
          const w = t * t * (3 - 2 * t);
          for (let k = 0; k < 3; k++) off[i * 3 + k] += (a[k] - off[i * 3 + k]) * w;
        });
      }
      bodyOffsets[name] = off;
      const co = new Float32Array(verts.length * 3);
      verts.forEach((v, i) => {
        for (let k = 0; k < 3; k++) co[i * 3 + k] = v[k] + off[i * 3 + k];
      });
      const key = body.shape_key_add({ name, from_mix: false });
      key.data.foreach_set('co', co);
      key.slider_min = 0;
      key.slider_max = 1;
      key.value = 0;
    }
    bpy.context.view_layer.update();
    // Every rider's parent is unrotated and unscaled, so a world offset is also a local one.
    for (const [ob, anchor, fixed] of riders) {
      const at = ob.matrix_world.translation;
      for (const name of BODY_KEYS) {
        const d = fixed[name] ?? bodyOffset(name, anchor);
        empty(`${ob.name}_${name}`, [at.x + d[0], at.y + d[1], at.z + d[2]], ob.parent, col, roles);
      }
    }
    for (const ob of followers) {
      const mw = ob.matrix_world;
      const m = [0, 1, 2].map((r) => [0, 1, 2, 3].map((c) => mw[r][c]));
      const inv = mw.to_3x3().inverted();
      const im = [0, 1, 2].map((r) => [0, 1, 2].map((c) => inv[r][c]));
      const me = ob.data;
      const n = me.vertices.length;
      const co = new Float32Array(n * 3);
      me.vertices.foreach_get('co', co);
      if (!me.shape_keys) ob.shape_key_add({ name: 'Basis', from_mix: false });
      for (const name of BODY_KEYS) {
        const out = new Float32Array(n * 3);
        for (let i = 0; i < n; i++) {
          const l = [co[i * 3], co[i * 3 + 1], co[i * 3 + 2]];
          const w = [0, 1, 2].map((r) => m[r][0] * l[0] + m[r][1] * l[1] + m[r][2] * l[2] + m[r][3]);
          const d = name === 'Boxy' ? boxyOffset(w.map((v, k) => v - BODY_CENTER[k])) : bodyOffset(name, w);
          for (let r = 0; r < 3; r++) out[i * 3 + r] = l[r] + im[r][0] * d[0] + im[r][1] * d[1] + im[r][2] * d[2];
        }
        const key = ob.shape_key_add({ name, from_mix: false });
        key.data.foreach_set('co', out);
        key.slider_min = 0;
        key.slider_max = 1;
        key.value = 0;
      }
    }
  };

  // ---- eyes: a sphere sunk into the body, a pupil and a glint lying on its surface
  // `look` is where the pupil points; `pupil` and `glint` are their angular radii.
  // `rim` draws an ink line where an eye sunk into the body meets the skin, since the eye's own
  // outline shell is hidden inside the body there.
  // The parts hang under `parent`, or under a new `<prefix>EyeMount` empty at the eye's centre.
  // `boxRim`: give the rim a Boxy key, a circle where the eye meets the box's flat front, which
  // is that far behind the eye's front.
  const eyeball = (prefix, center, radius, look, { pupil, glint, parent, thickness, rim = 0, boxRim = 0 }) => {
    const c = Vector(center);
    const w = Vector(look).normalized();
    parent ??= empty(`${prefix}EyeMount`, c.toArray(), root, col, roles);
    const eye = ellipsoid(`${prefix}Eye`, c.toArray(), [radius, radius, radius], mWhite, { rings: 24, segs: 48, collection: col });
    add(eye, { parent, thickness });
    if (rim) {
      const u = (Math.abs(w.z) < 0.9 ? Vector([0, 0, 1]) : Vector([1, 0, 0])).cross(w).normalized();
      const v = w.cross(u);
      const onEye = (th, ph) => c.add(w.mul(Math.cos(th)).add(u.mul(Math.sin(th) * Math.cos(ph)).add(v.mul(Math.sin(th) * Math.sin(ph)))).mul(radius));
      const inBody = (p) => inside(p.sub(Vector(BODY_CENTER)));
      const loop = sample((t) => {
        const ph = 2 * Math.PI * t;
        let lo = 0;
        let hi = Math.PI;
        for (let i = 0; i < 30; i++) {
          const mid = (lo + hi) / 2;
          if (inBody(onEye(mid, ph))) hi = mid;
          else lo = mid;
        }
        return onEye(hi, ph).sub(c).toArray();
      }, 49);
      const r = tubeData(loop, () => rim, 8);
      const rimOb = meshObject(prefix ? `${prefix}Rim` : 'EyeRim', r.verts, r.faces, mInk, col);
      rimOb.location = c.toArray();
      if (boxRim) {
        rimOb.shape_key_add({ name: 'Basis', from_mix: false });
        const th = Math.acos((radius - boxRim) / radius);
        const flat = tubeData(sample((t) => onEye(th, 2 * Math.PI * t).sub(c).toArray(), 49), () => rim, 8);
        const key = rimOb.shape_key_add({ name: 'Boxy', from_mix: false });
        key.data.foreach_set('co', flat.verts.flat());
        key.value = 0;
      }
      add(rimOb, { line: false, parent });
    }
    const p = capData(radius * 1.012, w.toArray(), pupil);
    const pupilOb = meshObject(`${prefix}Pupil`, p.verts, p.faces, mInk, col);
    pupilOb.location = c.toArray();
    add(pupilOb, { line: false, parent });
    // The glint sits at the pupil's upper-left edge, as in the flat mascot.
    let side = Vector([-0.6, 0, 0.5]);
    side = side.sub(w.mul(side.dot(w))).normalized();
    const a = pupil * 0.5;
    const g = capData(radius * 1.024, w.mul(Math.cos(a)).add(side.mul(Math.sin(a))).toArray(), glint, { rings: 3, segs: 20 });
    const glintOb = meshObject(`${prefix}Glint`, g.verts, g.faces, mWhite, col);
    glintOb.location = c.toArray();
    add(glintOb, { line: false, parent });
    return parent;
  };

  // The main eye: its front stands a little proud of the face.
  const EYE_R = 0.42;
  const EYE_PROUD = 0.15;
  const eyeAt = frontSurface(body, 124, 110);
  const eyeC = eyeAt.point.add(Vector([0, EYE_R - EYE_PROUD, 0]));
  const eyeMount = eyeball('', eyeC, EYE_R, [0, -1, -0.06], { pupil: 0.42, glint: 0.13, thickness: 0.04, rim: 0.03, boxRim: EYE_PROUD });
  // On the box the eye moves straight back or forward, to stand as proud of the flat front.
  ride(eyeMount, eyeAt.point, { Boxy: [0, BODY_CENTER[1] - BOX.half[1] - eyeAt.point.y, 0] });
  socket(eyeC, EYE_R + 0.04, EYE_R + 0.3, eyeAt.point, ['Spiky']);

  // The mutant eye: a smaller twin above-left of the main one, along the surface normal.
  const MUT_R = 0.2;
  const mutAt = frontSurface(body, 78, 76);
  const mutC = mutAt.point.sub(mutAt.normal.mul(MUT_R - 0.09));
  const mutLook = mutAt.normal.add(Vector([0.1, -1, -0.05])).toArray();
  ride(eyeball('Mutant', mutC, MUT_R, mutLook, { pupil: 0.44, glint: 0.14, rim: 0.022 }), mutAt.point);
  socket(mutC, MUT_R + 0.03, MUT_R + 0.18, mutAt.point, ['Spiky']);

  // ---- cheeks
  for (const [name, x] of [['CheekL', 82], ['CheekR', 166]]) {
    const at = frontSurface(body, x, 150, 0.0);
    const cheek = ellipsoid(name, at.point.toArray(), [0.11, 0.065, 0.03], mCheek, { collection: col });
    cheek.rotation_euler = at.normal.to_track_quat('Z', 'Y').to_euler();
    add(cheek, { line: false });
    follow(cheek);
  }

  // ---- smile, and its frown as a shape key
  const quad = (a, c, b, t) => [0, 1].map((i) => (1 - t) * (1 - t) * a[i] + 2 * (1 - t) * t * c[i] + t * t * b[i]);
  const mouthPath = (a, c, b) =>
    sample((t) => {
      const [x, y] = quad(a, c, b, t);
      return frontSurface(body, x, y, 0.012).point.toArray();
    }, 24);
  const mouthRadius = (t) => 0.032 * (0.75 + 0.25 * Math.sin(Math.PI * t));
  const smileData = tubeData(mouthPath([99, 164], [124, 190], [149, 164]), mouthRadius, 10);
  const smile = meshObject('Smile', smileData.verts, smileData.faces, mInk, col);
  smile.shape_key_add({ name: 'Basis', from_mix: false });
  const frownData = tubeData(mouthPath([102, 174], [124, 152], [146, 174]), mouthRadius, 10);
  const frown = smile.shape_key_add({ name: 'Frown', from_mix: false });
  frown.data.foreach_set('co', frownData.verts.flat());
  frown.value = 0;
  add(smile, { line: false });
  follow(smile);
  const mouthAt = frontSurface(body, 124, 180).point.toArray();

  // ---- eye on a stalk. The stalk bends with its Droop key; the eye rides StalkTip, which a
  // viewer moves toward StalkTipDroop by the same amount.
  const stalkRoot = frontSurface(body, 122, 50).point.add(Vector([0, 0.18, -0.02]));
  const stalkPivot = empty('StalkPivot', stalkRoot.toArray(), root, col, roles);
  const STALK_R = 0.155;
  const stalkRadius = (t) => 0.038 - 0.008 * t;
  const stalkCurve = (pts) => {
    const path = sample((t) => bezier(...pts, t), 20);
    const end = Vector(pts[3]);
    const tip = end.add(end.sub(Vector(pts[2])).normalized().mul(STALK_R * 0.7));
    return { data: tubeData(path, stalkRadius, 10), tip };
  };
  const up = stalkCurve([stalkRoot.toArray(), svg(116, 20, 0.12), svg(130, 0, 0.08), svg(140, -8, 0.02)]);
  // Drooped: it rises, flops over to the right, a little toward the camera, and hangs there.
  const down = stalkCurve([stalkRoot.toArray(), svg(122, 10, 0.02), svg(180, -6, -0.2), svg(200, 56, -0.32)]);
  const stalk = meshObject('Stalk', up.data.verts, up.data.faces, mStem, col);
  stalk.shape_key_add({ name: 'Basis', from_mix: false });
  const droop = stalk.shape_key_add({ name: 'Droop', from_mix: false });
  droop.data.foreach_set('co', down.data.verts.flat());
  droop.value = 0;
  add(stalk, { parent: stalkPivot });
  ride(stalkPivot, stalkRoot);
  const stalkTip = empty('StalkTip', up.tip.toArray(), stalkPivot, col, roles);
  const tipDroop = empty('StalkTipDroop', down.tip.toArray(), stalkPivot, col, roles);
  tipDroop.rotation_euler = [0.55, 0, 0.05];
  const stalkLook = [0.25, -1, -0.25];
  eyeball('Stalk', up.tip, STALK_R, stalkLook, { pupil: 0.48, glint: 0.16, parent: stalkTip });

  // ---- leafy sprouts
  SPROUTS.forEach((s, i) => {
    const start = Vector(svg(...s.from, s.depth[0]));
    const pivot = empty(`LeafPivot${i}`, start.toArray(), root, col, roles);
    const pts = [start.toArray(), svg(...s.c1, s.depth[1]), svg(...s.c2, s.depth[1]), svg(...s.to, s.depth[1])];
    const stemData = tubeData(sample((t) => bezier(...pts, t), 16), (t) => 0.036 - 0.01 * t, 10);
    add(meshObject(`Sprout${i}`, stemData.verts, stemData.faces, mStem, col), { parent: pivot });
    ride(pivot, start);

    // The leaf: a lens, long axis from the stem's end toward the SVG leaf tip.
    const base = Vector(svg(...s.to, s.depth[1]));
    const tip = Vector(svg(...s.tip, s.depth[1]));
    const axis = tip.sub(base);
    const len = axis.length / 2 + 0.03;
    const leafVerts = sphereData(12, 24, (d) => {
      const w = Math.pow(1 - d[0] * d[0], 0.35);
      return [d[0] * len, d[1] * 0.035 * w, d[2] * 0.11 * w];
    });
    const leaf = meshObject(`Leaf${i}`, leafVerts.verts, leafVerts.faces, mLeaf, col);
    leaf.location = base.add(axis.mul(0.5)).toArray();
    leaf.rotation_euler = axis.normalized().to_track_quat('X', 'Z').to_euler();
    add(leaf, { parent: pivot });
  });

  // ---- orbit ring and floating dots
  bpy.ops.mesh.primitive_torus_add({
    major_radius: 1.2,
    minor_radius: 0.024,
    major_segments: 128,
    minor_segments: 12,
    location: svg(118, 120),
    rotation: [(28 * Math.PI) / 180, (-16 * Math.PI) / 180, 0],
  });
  const ring = bpy.context.active_object;
  ring.name = 'Ring';
  for (const c of Array.from(ring.users_collection)) c.objects.unlink(ring);
  col.objects.link(ring);
  ring.data.materials.append(mStem);
  ring.data.shade_smooth();
  add(ring, { line: false });

  const dots = [
    [22, 80, 4.5, -0.3],
    [214, 150, 4, -0.4],
    [202, 60, 3.4, 0.3],
    [30, 172, 3, 0.2],
  ];
  dots.forEach(([x, y, r, depth], i) => {
    const d = ellipsoid(`Dot${i}`, svg(x, y, depth), [r / 100 * 1.6, r / 100 * 1.6, r / 100 * 1.6], mLeaf, { collection: col });
    add(d, { line: false });
  });

  applyFollowers();
  return { root: root.name, parts: parts.map((p) => p.name), roles, collection: col.name };
}

// Sets a shape key (a body key, Frown or Droop) on every part that has it.
export function setKey(roles, name, value) {
  for (const obName of Object.values(roles)) {
    const block = bpy.data.objects.get(obName)?.data?.shape_keys?.key_blocks?.get(name);
    if (block) block.value = value;
  }
  // Rigid parts: each empty with markers sits at its rest plus every key's share of the way.
  const weights = Object.fromEntries(BODY_KEYS.map((k) => [k, bpy.data.objects.get(roles.Body).data.shape_keys.key_blocks.get(k).value]));
  for (const [role, obName] of Object.entries(roles)) {
    if (!roles[`${role}_${BODY_KEYS[0]}`]) continue;
    const ob = bpy.data.objects.get(obName);
    const rest = ob['rest'] ?? [...ob.location];
    ob['rest'] = rest;
    for (let i = 0; i < 3; i++) {
      let v = rest[i];
      for (const k of BODY_KEYS) v += (bpy.data.objects.get(roles[`${role}_${k}`]).location[i] - rest[i]) * weights[k];
      ob.location[i] = v;
    }
  }
  if (name === 'Droop') {
    const tip = bpy.data.objects.get(roles.StalkTip);
    const to = bpy.data.objects.get(roles.StalkTipDroop);
    const from = tip['rest'] ?? [...tip.location, ...tip.rotation_euler];
    tip['rest'] = from;
    for (let i = 0; i < 3; i++) {
      tip.location[i] = from[i] + (to.location[i] - from[i]) * value;
      tip.rotation_euler[i] = from[3 + i] + (to.rotation_euler[i] - from[3 + i]) * value;
    }
  }
}
