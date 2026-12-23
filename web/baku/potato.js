// The Mutato mascot as a 3D model, built procedurally in Blender through Baku (`ba`).
//
// The geometry follows the flat SVG in src/components/Mascot.astro: one SVG unit is 1/100 of a
// Blender unit, SVG x maps to Blender X (centred on x=120) and SVG y maps to Blender Z (the
// ground line, y=200, is Z=0). The mascot faces -Y, toward a front camera.
//
// Each part is its own object so the web viewer can move parts on their own, and the
// mutations that change a shape are shape keys, which glTF carries as morph targets.

import bpy from 'bpy';
import { Vector } from 'mathutils';

export const COLORS = {
  body: '#e7a94e',
  ink: '#23201c',
  leaf: '#3fa34d',
  stem: '#2f8c3c',
  cheek: '#ff9a7a',
  white: '#ffffff',
  red: '#e5392e',
  gold: '#ffc629',
  party: '#7a4fd6',
  mark: '#6f4d27',
  leather: '#3d3e4a',
  lapel: '#565968',
  seam: '#74778c',
  lens: '#2d3654',
  metal: '#aab6c6',
  glass: '#9fd8ff',
  snow: '#f3f8ff',
  carrot: '#ff8a2a',
  twig: '#7d5532',
};

export const svg = (x, y, depth = 0) => [(x - 120) / 100, depth, (200 - y) / 100];

function srgbToLinear(c) {
  return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
}
export function hexLinear(hex) {
  const n = parseInt(hex.slice(1), 16);
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255].map((v) => srgbToLinear(v / 255));
}

// A cel-shaded material: diffuse lighting quantised to two bands, multiplied by the base colour,
// emitted flat. glTF only keeps the base colour; the web viewer does its own toon shading.
export function toonMaterial(name, hex, { shadow = 0.78 } = {}) {
  const existing = bpy.data.materials.get(name);
  if (existing) return existing;
  const mat = bpy.data.materials.new(name);
  const nt = mat.node_tree;
  const nodes = nt.nodes;
  for (const n of Array.from(nodes)) nodes.remove(n);
  const out = nodes.new('ShaderNodeOutputMaterial');
  const diff = nodes.new('ShaderNodeBsdfDiffuse');
  const s2r = nodes.new('ShaderNodeShaderToRGB');
  const ramp = nodes.new('ShaderNodeValToRGB');
  const mix = nodes.new('ShaderNodeMix');
  const emit = nodes.new('ShaderNodeEmission');
  // A Principled BSDF beside the toon chain, unlinked, so the glTF exporter finds the colour.
  const pbr = nodes.new('ShaderNodeBsdfPrincipled');
  const lin = hexLinear(hex);
  pbr.inputs.get('Base Color').default_value = [...lin, 1];
  pbr.inputs.get('Roughness').default_value = 0.8;

  ramp.color_ramp.interpolation = 'CONSTANT';
  const els = ramp.color_ramp.elements;
  els[0].position = 0;
  els[0].color = [shadow, shadow, shadow, 1];
  els[1].position = 0.32;
  els[1].color = [1, 1, 1, 1];

  mix.data_type = 'RGBA';
  mix.blend_type = 'MULTIPLY';
  mix.inputs.get('Factor').default_value = 1;
  mix.inputs.get('B').default_value = [...lin, 1];

  nt.links.new(diff.outputs.get('BSDF'), s2r.inputs.get('Shader'));
  nt.links.new(s2r.outputs.get('Color'), ramp.inputs.get('Fac'));
  nt.links.new(ramp.outputs.get('Color'), mix.inputs.get('A'));
  nt.links.new(mix.outputs.get('Result'), emit.inputs.get('Color'));
  nt.links.new(emit.outputs.get('Emission'), out.inputs.get('Surface'));
  mat.diffuse_color = [...lin, 1];
  return mat;
}

// The sticker outline: a flat ink material shown only on back faces of a flipped shell.
export function inkMaterial() {
  const existing = bpy.data.materials.get('Outline');
  if (existing) return existing;
  const mat = bpy.data.materials.new('Outline');
  const nt = mat.node_tree;
  for (const n of Array.from(nt.nodes)) nt.nodes.remove(n);
  const out = nt.nodes.new('ShaderNodeOutputMaterial');
  const emit = nt.nodes.new('ShaderNodeEmission');
  emit.inputs.get('Color').default_value = [...hexLinear(COLORS.ink), 1];
  // The shell wraps its object, so it must not shadow it: shadow rays pass straight through.
  const path = nt.nodes.new('ShaderNodeLightPath');
  const clear = nt.nodes.new('ShaderNodeBsdfTransparent');
  const mix = nt.nodes.new('ShaderNodeMixShader');
  nt.links.new(path.outputs.get('Is Shadow Ray'), mix.inputs.get('Fac'));
  nt.links.new(emit.outputs.get('Emission'), mix.inputs[1]);
  nt.links.new(clear.outputs.get('BSDF'), mix.inputs[2]);
  nt.links.new(mix.outputs.get('Shader'), out.inputs.get('Surface'));
  mat.use_backface_culling = true;
  mat.use_backface_culling_shadow = true;
  mat.use_transparent_shadow = true;
  mat.diffuse_color = [...hexLinear(COLORS.ink), 1];
  return mat;
}

export function addOutline(ob, thickness = 0.022) {
  if (ob.modifiers.get('Outline')) return;
  ob.data.materials.append(inkMaterial());
  const mod = ob.modifiers.new('Outline', 'SOLIDIFY');
  mod.thickness = thickness;
  mod.offset = 1;
  mod.use_flip_normals = true;
  mod.use_rim = false;
  mod.material_offset = ob.data.materials.length - 1;
}

function link(ob, collection) {
  (collection ?? bpy.context.scene.collection).objects.link(ob);
  return ob;
}

export function meshObject(name, verts, faces, mat, collection) {
  const me = bpy.data.meshes.new(name);
  me.from_pydata(verts, [], faces);
  me.update();
  const ob = bpy.data.objects.new(name, me);
  link(ob, collection);
  if (mat) me.materials.append(mat);
  me.shade_smooth();
  return ob;
}

// A UV sphere around the origin; `shape(dir)` returns the radius along the unit vector `dir`.
export function sphereData(rings, segs, shape) {
  const verts = [];
  const faces = [];
  verts.push(shape([0, 0, 1]).map((v) => v));
  for (let r = 1; r < rings; r++) {
    const th = (Math.PI * r) / rings;
    for (let s = 0; s < segs; s++) {
      const ph = (2 * Math.PI * s) / segs;
      const dir = [Math.sin(th) * Math.cos(ph), Math.sin(th) * Math.sin(ph), Math.cos(th)];
      verts.push(shape(dir));
    }
  }
  verts.push(shape([0, 0, -1]));
  const idx = (r, s) => 1 + (r - 1) * segs + (s % segs);
  for (let s = 0; s < segs; s++) faces.push([0, idx(1, s), idx(1, s + 1)]);
  for (let r = 1; r < rings - 1; r++)
    for (let s = 0; s < segs; s++) faces.push([idx(r, s), idx(r + 1, s), idx(r + 1, s + 1), idx(r, s + 1)]);
  const last = verts.length - 1;
  for (let s = 0; s < segs; s++) faces.push([last, idx(rings - 1, s + 1), idx(rings - 1, s)]);
  return { verts, faces };
}

export function ellipsoid(name, center, radii, mat, { rings = 16, segs = 32, collection } = {}) {
  const { verts, faces } = sphereData(rings, segs, (d) => [d[0] * radii[0], d[1] * radii[1], d[2] * radii[2]]);
  const ob = meshObject(name, verts, faces, mat, collection);
  ob.location = center;
  return ob;
}

// A patch of a sphere of radius `radius` around its centre: the points within `angle` radians of
// the unit vector `dir`. Pupils and glints are these, so they lie on the eyeball's surface and
// stay on it when they turn about the eyeball's centre.
export function capData(radius, dir, angle, { rings = 6, segs = 32 } = {}) {
  const w = Vector(dir).normalized();
  const u = (Math.abs(w.z) < 0.9 ? Vector([0, 0, 1]) : Vector([1, 0, 0])).cross(w).normalized();
  const v = w.cross(u);
  const at = (th, ph) =>
    w
      .mul(Math.cos(th))
      .add(u.mul(Math.sin(th) * Math.cos(ph)).add(v.mul(Math.sin(th) * Math.sin(ph))))
      .mul(radius)
      .toArray();
  const verts = [at(0, 0)];
  const faces = [];
  for (let r = 1; r <= rings; r++)
    for (let s = 0; s < segs; s++) verts.push(at((angle * r) / rings, (2 * Math.PI * s) / segs));
  const idx = (r, s) => 1 + (r - 1) * segs + (s % segs);
  for (let s = 0; s < segs; s++) faces.push([0, idx(1, s), idx(1, s + 1)]);
  for (let r = 1; r < rings; r++)
    for (let s = 0; s < segs; s++) faces.push([idx(r, s), idx(r + 1, s), idx(r + 1, s + 1), idx(r, s + 1)]);
  return { verts, faces };
}

// Axis-aligned boxes as one mesh, each `{ at, size }` with its own eight corners.
export function boxesData(boxes) {
  const verts = [];
  const faces = [];
  const corners = [[-1, -1, -1], [1, -1, -1], [1, 1, -1], [-1, 1, -1], [-1, -1, 1], [1, -1, 1], [1, 1, 1], [-1, 1, 1]];
  const sides = [[0, 3, 2, 1], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]];
  for (const { at, size } of boxes) {
    const first = verts.length;
    for (const c of corners) verts.push(c.map((s, i) => at[i] + (s * size[i]) / 2));
    for (const side of sides) faces.push(side.map((i) => first + i));
  }
  return { verts, faces };
}

// A closed ring in the XY plane, `rx` by `ry`, its tube's radius `radius(angle)`.
export function ringData(rx, ry, radius, { segs = 64, sides = 12 } = {}) {
  const verts = [];
  const faces = [];
  for (let i = 0; i < segs; i++) {
    const a = (2 * Math.PI * i) / segs;
    const r = radius(a);
    for (let s = 0; s < sides; s++) {
      const b = (2 * Math.PI * s) / sides;
      verts.push([(rx + r * Math.cos(b)) * Math.cos(a), (ry + r * Math.cos(b)) * Math.sin(a), r * Math.sin(b)]);
    }
  }
  const idx = (i, s) => (i % segs) * sides + (s % sides);
  for (let i = 0; i < segs; i++)
    for (let s = 0; s < sides; s++) faces.push([idx(i, s), idx(i + 1, s), idx(i + 1, s + 1), idx(i, s + 1)]);
  return { verts, faces };
}

// A surface of revolution round Z: `profile` is its [radius, height] points, from the bottom up.
export function latheData(profile, segs = 48) {
  const verts = profile.flatMap(([r, z]) =>
    Array.from({ length: segs }, (_, s) => [r * Math.cos((2 * Math.PI * s) / segs), r * Math.sin((2 * Math.PI * s) / segs), z]),
  );
  const faces = [];
  for (let i = 0; i + 1 < profile.length; i++)
    for (let s = 0; s < segs; s++) {
      const n = (s + 1) % segs;
      faces.push([i * segs + s, i * segs + n, (i + 1) * segs + n, (i + 1) * segs + s]);
    }
  return { verts, faces };
}

// Cubic bezier through four points.
export function bezier(p0, p1, p2, p3, t) {
  const u = 1 - t;
  return [0, 1, 2].map((i) => u * u * u * p0[i] + 3 * u * u * t * p1[i] + 3 * u * t * t * p2[i] + t * t * t * p3[i]);
}

// A tube swept along `points` with radius `radius(t)`, capped at both ends.
export function tubeData(points, radius, sides = 12) {
  const verts = [];
  const faces = [];
  const n = points.length;
  let prevNormal = null;
  for (let i = 0; i < n; i++) {
    const p = Vector(points[i]);
    const a = Vector(points[Math.max(0, i - 1)]);
    const b = Vector(points[Math.min(n - 1, i + 1)]);
    const tangent = b.sub(a).normalized();
    let normal = prevNormal ?? (Math.abs(tangent.z) < 0.9 ? Vector([0, 0, 1]) : Vector([1, 0, 0]));
    normal = normal.sub(tangent.mul(normal.dot(tangent))).normalized();
    prevNormal = normal;
    const binormal = tangent.cross(normal);
    const r = radius(i / (n - 1));
    for (let s = 0; s < sides; s++) {
      const ang = (2 * Math.PI * s) / sides;
      const off = normal.mul(Math.cos(ang) * r).add(binormal.mul(Math.sin(ang) * r));
      verts.push(p.add(off).toArray());
    }
  }
  for (let i = 0; i < n - 1; i++)
    for (let s = 0; s < sides; s++) {
      const a = i * sides + s;
      const b = i * sides + ((s + 1) % sides);
      faces.push([a, b, b + sides, a + sides]);
    }
  // Rounded caps: a centre vertex pushed out along the tangent.
  const startTan = Vector(points[1]).sub(Vector(points[0])).normalized();
  const endTan = Vector(points[n - 1]).sub(Vector(points[n - 2])).normalized();
  const c0 = verts.length;
  verts.push(Vector(points[0]).sub(startTan.mul(radius(0) * 0.8)).toArray());
  const c1 = verts.length;
  verts.push(Vector(points[n - 1]).add(endTan.mul(radius(1) * 0.8)).toArray());
  for (let s = 0; s < sides; s++) {
    faces.push([c0, (s + 1) % sides, s]);
    const base = (n - 1) * sides;
    faces.push([c1, base + s, base + ((s + 1) % sides)]);
  }
  return { verts, faces };
}

export function sample(fn, count) {
  return Array.from({ length: count }, (_, i) => fn(i / (count - 1)));
}

// Deterministic pseudo-random numbers, so every rebuild gives the same potato.
export function rng(seed) {
  let s = seed >>> 0;
  return () => {
    s = (s + 0x6d2b79f5) >>> 0;
    let t = s;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

// Gaussian lumps over a sphere: the potato's knobbly surface.
export function lumpField(seed, count, amp) {
  const rand = rng(seed);
  const lumps = Array.from({ length: count }, () => {
    const z = rand() * 2 - 1;
    const ph = rand() * Math.PI * 2;
    const r = Math.sqrt(1 - z * z);
    return { d: [r * Math.cos(ph), r * Math.sin(ph), z], a: (rand() * 2 - 1) * amp, w: 6 + rand() * 10 };
  });
  return (dir) => {
    let sum = 0;
    for (const l of lumps) {
      const dot = dir[0] * l.d[0] + dir[1] * l.d[1] + dir[2] * l.d[2];
      sum += l.a * Math.exp(-l.w * (1 - dot));
    }
    return sum;
  };
}

// A world the camera sees as a flat colour that lights nothing, so the toon bands come from the
// key light alone. `ambient` is how much of the colour still lights the scene.
export function cameraOnlyWorld(hex, ambient = 0.25) {
  const world = bpy.data.worlds.get('World') ?? bpy.data.worlds.new('World');
  bpy.context.scene.world = world;
  const nt = world.node_tree;
  for (const n of Array.from(nt.nodes)) nt.nodes.remove(n);
  const out = nt.nodes.new('ShaderNodeOutputWorld');
  const seen = nt.nodes.new('ShaderNodeBackground');
  const lit = nt.nodes.new('ShaderNodeBackground');
  const path = nt.nodes.new('ShaderNodeLightPath');
  const mix = nt.nodes.new('ShaderNodeMixShader');
  const col = [...hexLinear(hex), 1];
  seen.inputs.get('Color').default_value = col;
  lit.inputs.get('Color').default_value = col;
  lit.inputs.get('Strength').default_value = ambient;
  nt.links.new(path.outputs.get('Is Camera Ray'), mix.inputs.get('Fac'));
  nt.links.new(lit.outputs.get('Background'), mix.inputs[1]);
  nt.links.new(seen.outputs.get('Background'), mix.inputs[2]);
  nt.links.new(mix.outputs.get('Shader'), out.inputs.get('Surface'));
  return world;
}
