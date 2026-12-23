// Shared three.js pieces for the mascot hero: the mascot GLB (built in Blender by web/baku/), a
// two-band toon look that matches the Blender renders, and inverted-hull sticker outlines.

import * as THREE from 'three';
import { MeshoptDecoder } from 'three/examples/jsm/libs/meshopt_decoder.module.js';
import { GLTFLoader } from 'three/examples/jsm/loaders/GLTFLoader.js';

export const INK = 0x23201c;
export const SNOW = 0xf3f8ff;

// Blender material name -> colour. The GLB keeps the names; its colours are thrown away.
const PALETTE: Record<string, number> = {
  Potato: 0xe7a94e,
  Ink: INK,
  EyeWhite: 0xffffff,
  Leaf: 0x3fa34d,
  Stem: 0x2f8c3c,
  Cheek: 0xff9a7a,
  Red: 0xe5392e,
  Gold: 0xffc629,
  Fluff: 0xffffff,
  Shades: INK,
  Lens: 0x2d3654,
  ShadesGlint: 0xffffff,
  Party: 0x7a4fd6,
  SpudMark: 0x6f4d27,
  Leather: 0x3d3e4a,
  Lapel: 0x565968,
  Seam: 0x74778c,
  Metal: 0xaab6c6,
  Pack: 0xaab6c6,
  Visor: 0x9fd8ff,
  Bubble: 0x9fd8ff,
  Snow: SNOW,
  Carrot: 0xff8a2a,
  Twig: 0x7d5532,
};
// Glass: how much of its colour shows (the visor is thin enough to leave the face its colours) and
// the half-sizes of the ellipsoid it is a piece of, about its own origin.
const GLASS: Record<string, { opacity: number; radii: [number, number, number] }> = {
  Visor: { opacity: 0.1, radii: [0.86, 0.82, 0.93] },
  Bubble: { opacity: 0.28, radii: [0.25, 0.25, 0.25] },
};
// Materials of the parts with corners, shaded flat face by face. Their normals stay smooth, which
// keeps the outline's hull closed at the corners.
const FACETED = new Set(['Gold', 'Shades', 'Lens', 'ShadesGlint', 'Pack']);

// Parts drawn without an outline, as in the Blender build (small or flat on the surface).
const NO_OUTLINE = /^(Pupil|Glint|Cheek|Smile|Ring|Dot|EyeRim|MutantRim|MutantPupil|MutantGlint|StalkPupil|StalkGlint|Shades|Visor|Bubble$|PartyHatSpots|SpudMarks|JacketSeams|SnowButtons|CarrotSeam|TwigSeam|ScarfSeam|TopHatSeam)/;
// Parts too fine for the full line: the blower's turns of paper lie close together.
const FINE_OUTLINE = /^(Blower|JacketZips|JacketStuds)/;

let gradient: THREE.DataTexture | null = null;
/** Two flat bands, the shadow one at 78%: the same split as the Blender toon ramp. */
export function toonGradient(): THREE.DataTexture {
  if (gradient) return gradient;
  const data = new Uint8Array([199, 199, 199, 255, 255, 255, 255, 255]);
  gradient = new THREE.DataTexture(data, 2, 1, THREE.RGBAFormat);
  gradient.minFilter = THREE.NearestFilter;
  gradient.magFilter = THREE.NearestFilter;
  gradient.needsUpdate = true;
  return gradient;
}

/**
 * Makes a material glass, with streaks of light reflected in it. A reflection depends on which way
 * the glass faces the viewer, not on where on the glass it is, so the streaks slide over the glass
 * as it turns. They go half as far as a true reflection would, or they would slip off its edge.
 */
function glaze(m: THREE.MeshToonMaterial, { opacity, radii }: (typeof GLASS)[string]): void {
  m.transparent = true;
  m.opacity = opacity;
  m.depthWrite = false;
  m.onBeforeCompile = (shader) => {
    shader.uniforms.glassRadii = { value: new THREE.Vector3(...radii) };
    shader.vertexShader = shader.vertexShader
      .replace('#include <common>', '#include <common>\nuniform vec3 glassRadii;\nvarying vec3 vGlassNormal;\nvarying vec3 vGlassFront;')
      // The ellipsoid's own normal: the mesh's follows the potato's lumps, which would bend the streaks.
      .replace('#include <project_vertex>', '#include <project_vertex>\nvGlassNormal = normalMatrix * (position / (glassRadii * glassRadii));\nvGlassFront = normalMatrix * vec3(0.0, 0.0, 1.0);');
    shader.fragmentShader = shader.fragmentShader
      .replace(
        '#include <common>',
        `#include <common>
        varying vec3 vGlassNormal;
        varying vec3 vGlassFront;
        // Distance from p to an arc round the origin: its radius, middle angle and half-length (radians).
        float arcDistance(vec2 p, float radius, float middle, float halfLength) {
          float c = cos(middle), s = sin(middle);
          vec2 q = vec2(c * p.x + s * p.y, c * p.y - s * p.x);
          float past = max(0.0, abs(atan(q.y, q.x)) - halfLength) * radius;
          return length(vec2(length(p) - radius, past));
        }`,
      )
      .replace(
        '#include <dithering_fragment>',
        `#include <dithering_fragment>
        // How far this bit of glass leans from facing the viewer, right and up, and the whole of it.
        vec3 toViewer = normalize(vViewPosition);
        vec3 right = normalize(vec3(toViewer.z, 0.0, -toViewer.x));
        vec3 up = cross(toViewer, right);
        vec3 n = normalize(vGlassNormal), front = normalize(vGlassFront);
        vec2 lean = vec2(dot(right, n), dot(up, n)) - 0.5 * vec2(dot(right, front), dot(up, front));
        // A long and a short streak at the upper left, and a faint one opposite.
        float streaks = min(arcDistance(lean, 0.69, 2.27, 0.24) - 0.036, arcDistance(lean, 0.69, 2.7, 0.05) - 0.032);
        float faint = arcDistance(lean, 0.7, -0.8, 0.2) - 0.024;
        float aa = max(length(fwidth(lean)), 1e-4);
        float light = max(1.0 - smoothstep(-aa, aa, streaks), 0.55 * (1.0 - smoothstep(-aa, aa, faint)));
        gl_FragColor = mix(gl_FragColor, vec4(1.0), light);`,
      );
  };
  m.customProgramCacheKey = () => 'glass';
}

const materials = new Map<string, THREE.MeshToonMaterial>();
/** The toon material for a Blender material's name. */
export function toon(name: string): THREE.MeshToonMaterial {
  let m = materials.get(name);
  if (!m) {
    m = new THREE.MeshToonMaterial({ name, color: PALETTE[name] ?? 0xff00ff, gradientMap: toonGradient() });
    // three.js honours flatShading on every lit material, but only declares it on some.
    if (FACETED.has(name)) Object.assign(m, { flatShading: true });
    if (name in GLASS) glaze(m, GLASS[name]);
    materials.set(name, m);
  }
  return m;
}

/**
 * The sticker outline: back faces only, pushed out along the normal. Works with morph targets,
 * because the push happens after three.js has applied them. `userData.outline.value` is the
 * thickness, live.
 */
export function outlineMaterial(thickness: number): THREE.MeshBasicMaterial {
  const m = new THREE.MeshBasicMaterial({ color: INK, side: THREE.BackSide });
  const outline = { value: thickness };
  m.userData.outline = outline;
  m.onBeforeCompile = (shader) => {
    shader.uniforms.outline = outline;
    shader.vertexShader = shader.vertexShader
      .replace('void main() {', 'uniform float outline;\nvoid main() {')
      .replace('#include <project_vertex>', 'transformed += normalize(normal) * outline;\n#include <project_vertex>');
  };
  m.customProgramCacheKey = () => 'outline';
  return m;
}

/** Adds a hull mesh beside `mesh`, sharing its geometry and its morph weights. */
export function addOutline(mesh: THREE.Mesh, material: THREE.Material): THREE.Mesh {
  const hull = new THREE.Mesh(mesh.geometry, material);
  hull.name = `${mesh.name}__outline`;
  if (mesh.morphTargetInfluences) {
    hull.morphTargetInfluences = mesh.morphTargetInfluences;
    hull.morphTargetDictionary = mesh.morphTargetDictionary;
  }
  hull.renderOrder = -1;
  mesh.add(hull);
  return hull;
}

export interface Mascot {
  root: THREE.Object3D;
  /** Objects by their Blender name. */
  parts: Map<string, THREE.Object3D>;
  /** Every mesh carrying shape keys: the body's keys are on the skin parts too. */
  morphMeshes: THREE.Mesh[];
  /**
   * Empties carrying rigid parts (eyes, stalk, sprouts), each with where it goes at a key's full
   * strength: the `<name>_<key>` marker empties from the Blender build.
   */
  riders: { o: THREE.Object3D; rest: THREE.Vector3; offsets: Map<string, THREE.Vector3> }[];
  /** Current strength of each key, so riders can sum them. */
  weights: Map<string, number>;
}

let gltfPromise: Promise<THREE.Group> | null = null;
function loadGltf(url: string): Promise<THREE.Group> {
  gltfPromise ??= new GLTFLoader().setMeshoptDecoder(MeshoptDecoder).loadAsync(url).then((g) => g.scene);
  return gltfPromise;
}

/** Loads the mascot and restyles it: toon materials and, if asked, outlines. */
export async function loadMascot(url: string, { outline = 0.022 }: { outline?: number } = {}): Promise<Mascot> {
  const scene = (await loadGltf(url)).clone(true);
  const parts = new Map<string, THREE.Object3D>();
  const morphMeshes: THREE.Mesh[] = [];
  const hull = outline > 0 ? outlineMaterial(outline) : null;
  const fineHull = outline > 0 ? outlineMaterial(outline * 0.6) : null;
  const meshes: THREE.Mesh[] = [];
  scene.traverse((o) => {
    parts.set(o.name, o);
    if ((o as THREE.Mesh).isMesh) meshes.push(o as THREE.Mesh);
  });
  for (const mesh of meshes) {
    const src = mesh.material as THREE.Material;
    mesh.material = toon(src.name);
    // glTF splits a multi-material Blender object into child meshes named after the object.
    const owner = mesh.parent && !(mesh.parent as THREE.Mesh).isMesh && mesh.name.startsWith(mesh.parent.name) ? mesh.parent : mesh;
    if (mesh.morphTargetInfluences) morphMeshes.push(mesh);
    if (hull && fineHull && !NO_OUTLINE.test(owner.name)) addOutline(mesh, FINE_OUTLINE.test(owner.name) ? fineHull : hull);
  }
  const riders = new Map<string, Mascot['riders'][number]>();
  for (const [name, marker] of parts) {
    const match = /^(.+)_(Boxy|Spiky)$/.exec(name);
    const o = match && parts.get(match[1]);
    if (!match || !o) continue;
    let r = riders.get(o.name);
    if (!r) riders.set(o.name, (r = { o, rest: o.position.clone(), offsets: new Map() }));
    r.offsets.set(match[2], marker.position.clone().sub(r.rest));
  }
  const root = parts.get('Mascot') ?? scene;
  return { root, parts, morphMeshes, riders: [...riders.values()], weights: new Map() };
}

/**
 * Sets a shape key everywhere it applies, as one mutation moves the body and what rides it: on
 * every mesh that has it, and on the empties carrying rigid parts.
 */
export function setKey(m: Mascot, key: string, value: number): void {
  for (const mesh of m.morphMeshes) setMorph(mesh, key, value);
  m.weights.set(key, value);
  for (const r of m.riders) {
    if (!r.offsets.has(key)) continue;
    r.o.position.copy(r.rest);
    for (const [k, offset] of r.offsets) r.o.position.addScaledVector(offset, m.weights.get(k) ?? 0);
  }
}

export function setMorph(mesh: THREE.Mesh | undefined, key: string, value: number): void {
  if (!mesh?.morphTargetDictionary || !mesh.morphTargetInfluences) return;
  const i = mesh.morphTargetDictionary[key];
  if (i !== undefined) mesh.morphTargetInfluences[i] = value;
}

export function prefersReducedMotion(): boolean {
  return matchMedia('(prefers-reduced-motion: reduce)').matches;
}

export function webglAvailable(): boolean {
  try {
    const c = document.createElement('canvas');
    return !!(c.getContext('webgl2') ?? c.getContext('webgl'));
  } catch {
    return false;
  }
}

export const ease = {
  outBack: (t: number) => {
    const c1 = 1.70158;
    const c3 = c1 + 1;
    return 1 + c3 * Math.pow(t - 1, 3) + c1 * Math.pow(t - 1, 2);
  },
  inOut: (t: number) => (t < 0.5 ? 2 * t * t : 1 - Math.pow(-2 * t + 2, 2) / 2),
  /** Falls, then bounces twice on landing. */
  outBounce: (t: number) => {
    const n = 7.5625;
    if (t < 1 / 2.75) return n * t * t;
    if (t < 2 / 2.75) return n * (t - 1.5 / 2.75) ** 2 + 0.75;
    if (t < 2.5 / 2.75) return n * (t - 2.25 / 2.75) ** 2 + 0.9375;
    return n * (t - 2.625 / 2.75) ** 2 + 0.984375;
  },
};

/** Renders only while visible on screen; `tick` returns whether it wants another frame. */
export function renderLoop(el: Element, tick: (t: number, dt: number) => boolean | void): { wake: () => void } {
  let visible = false;
  let raf = 0;
  let last = 0;
  const frame = (now: number) => {
    raf = 0;
    const dt = last ? Math.min(0.05, (now - last) / 1000) : 0;
    last = now;
    const more = tick(now / 1000, dt);
    if (visible && more !== false) raf = requestAnimationFrame(frame);
    else last = 0;
  };
  const wake = () => {
    if (!raf && visible) raf = requestAnimationFrame(frame);
  };
  new IntersectionObserver((entries) => {
    visible = entries[entries.length - 1].isIntersecting;
    wake();
  }).observe(el);
  return { wake };
}
