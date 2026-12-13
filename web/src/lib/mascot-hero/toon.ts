// Shared three.js pieces for the mascot hero: the mascot GLB (built in Blender by web/baku/), a
// two-band toon look that matches the Blender renders, and inverted-hull sticker outlines.

import * as THREE from 'three';
import { GLTFLoader } from 'three/examples/jsm/loaders/GLTFLoader.js';

export const INK = 0x23201c;

// Blender material name -> colour. The GLB keeps the names; its colours are thrown away.
const PALETTE: Record<string, number> = {
  Potato: 0xe7a94e,
  Ink: INK,
  EyeWhite: 0xffffff,
  Leaf: 0x3fa34d,
  Stem: 0x2f8c3c,
  Cheek: 0xff9a7a,
};

// Parts drawn without an outline, as in the Blender build (small or flat on the surface).
const NO_OUTLINE = /^(Pupil|Glint|Cheek|Smile|Ring|Dot|EyeRim|MutantRim|MutantPupil|MutantGlint|StalkPupil|StalkGlint)/;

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

const materials = new Map<number, THREE.MeshToonMaterial>();
export function toon(color: number): THREE.MeshToonMaterial {
  let m = materials.get(color);
  if (!m) {
    m = new THREE.MeshToonMaterial({ color, gradientMap: toonGradient() });
    materials.set(color, m);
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
  gltfPromise ??= new GLTFLoader().loadAsync(url).then((g) => g.scene);
  return gltfPromise;
}

/** Loads the mascot and restyles it: toon materials and, if asked, outlines. */
export async function loadMascot(url: string, { outline = 0.022 }: { outline?: number } = {}): Promise<Mascot> {
  const scene = (await loadGltf(url)).clone(true);
  const parts = new Map<string, THREE.Object3D>();
  const morphMeshes: THREE.Mesh[] = [];
  const hull = outline > 0 ? outlineMaterial(outline) : null;
  const meshes: THREE.Mesh[] = [];
  scene.traverse((o) => {
    parts.set(o.name, o);
    if ((o as THREE.Mesh).isMesh) meshes.push(o as THREE.Mesh);
  });
  for (const mesh of meshes) {
    const src = mesh.material as THREE.Material;
    mesh.material = toon(PALETTE[src.name] ?? 0xff00ff);
    // glTF splits a multi-material Blender object into child meshes named after the object.
    const owner = mesh.parent && !(mesh.parent as THREE.Mesh).isMesh && mesh.name.startsWith(mesh.parent.name) ? mesh.parent : mesh;
    if (mesh.morphTargetInfluences) morphMeshes.push(mesh);
    if (hull && !NO_OUTLINE.test(owner.name)) addOutline(mesh, hull);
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
