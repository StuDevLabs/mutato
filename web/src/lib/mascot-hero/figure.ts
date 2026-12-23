// The potato on its stage: the model, its lights, its camera and its pose at a moment. The
// homepage hero (hero.ts) and the mascot playground both draw it through here.

import * as THREE from 'three';
import { HOME_CAMERA } from './camera';
import { createLooks, type Looks } from './looks';
import { ease, INK, SNOW, loadMascot, outlineMaterial, type Mascot } from './toon';

export interface Figure {
  canvas: HTMLCanvasElement;
  renderer: THREE.WebGLRenderer;
  camera: THREE.PerspectiveCamera;
  mascot: Mascot;
  looks: Looks;
  /**
   * Poses the potato as at `now` seconds, or at rest with nothing moving if null. `look` is where it
   * looks and turns to: across and up the canvas, -1 to 1 from edge to edge. `squash` presses it
   * down onto its shadow.
   */
  pose(now: number | null, look: THREE.Vector2, squash?: number): void;
  render(): void;
  /** Fits the canvas to its stage. */
  resize(stage: Element): void;
}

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

/** Builds the potato. `host` gets the CSS variables its backdrop reads (mascot-hero.css). */
export async function createFigure(host: HTMLElement): Promise<Figure> {
  const renderer = new THREE.WebGLRenderer({ antialias: true, alpha: true });
  renderer.setPixelRatio(Math.min(2, devicePixelRatio));
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  const canvas = renderer.domElement;
  canvas.className = 'mascot-hero__canvas';
  canvas.setAttribute('role', 'img');
  canvas.setAttribute('aria-label', 'The Mutato mascot in 3D: a potato with one big eye, an eye on a stalk, four leafy sprouts and an orbit ring');

  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(HOME_CAMERA.fov, 1, 0.1, 50);
  camera.position.set(...HOME_CAMERA.position);
  camera.lookAt(...HOME_CAMERA.target);
  scene.add(new THREE.HemisphereLight(0xfff6e0, 0x8a7a60, 1.3));
  const sun = new THREE.DirectionalLight(0xffffff, 2.2);
  sun.position.set(-3, 4, 4);
  scene.add(sun);

  const mascot = await loadMascot('/mascot/mascot.glb');
  // Wrap the mascot: `turn` follows the pointer, `flip` turns it over around its middle.
  const turn = new THREE.Group();
  const flip = new THREE.Group();
  flip.position.y = 1.0;
  mascot.root.position.y -= 1.0;
  flip.add(mascot.root);
  turn.add(flip);
  scene.add(turn);

  // The glow: the skin turns lime and lights up, its outline turns bright green and thickens
  // into a halo, and the aura behind (CSS, --glow) brightens. For a plain potato the skin dulls and
  // the aura goes (--plain). The body gets its own materials, but not the marks under it.
  const skins: THREE.MeshToonMaterial[] = [];
  const halos: THREE.MeshBasicMaterial[] = [];
  mascot.parts.get('Body')?.traverse((o) => {
    const mesh = o as THREE.Mesh;
    if (!mesh.isMesh || mesh.name === 'SpudMarks') return;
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
  const russet = new THREE.Color(0xc18c50);
  const snow = new THREE.Color(SNOW);
  const lime = new THREE.Color(0x9dff4a);
  const ink = new THREE.Color(INK);
  const neon = new THREE.Color(0x5dff2a);
  const colourSkin = (t: number, plain: number, frozen: number) => {
    for (const skin of skins) {
      skin.color.lerpColors(potato, russet, plain).lerp(snow, frozen).lerp(lime, t);
      skin.emissive.copy(neon);
      skin.emissiveIntensity = 0.55 * t;
    }
    for (const halo of halos) {
      halo.color.lerpColors(ink, neon, t);
      halo.userData.outline.value = 0.022 + 0.05 * t;
    }
    host.style.setProperty('--glow', String(t));
    host.style.setProperty('--plain', String(plain));
  };
  const looks = createLooks(mascot, flip, {
    skin: colourSkin,
    lift: (t) => host.style.setProperty('--lift', String(t)),
  });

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

  const pose = (now: number | null, look: THREE.Vector2, squash = 0) => {
    // A plain potato doesn't rock, or turn to the pointer.
    const alive = looks.apply(now);
    turn.rotation.y = look.x * 0.4 * alive;
    turn.rotation.x = -look.y * 0.12 * alive;
    // A ±2° rock every five seconds, lifting a little at each end of the swing, as the flat
    // mascot (components/Mascot.astro) rocks.
    const swing = now === null ? 0 : Math.cos(now * ((2 * Math.PI) / 5));
    turn.rotation.z = swing * ((2 * Math.PI) / 180) * alive;
    turn.position.y = swing * swing * 0.02 * alive;
    turn.scale.set(1 + squash / 2, 1 - squash, 1 + squash / 2);
    // The gaze is aimed with the eyes open: a squashed eyeball would skew it.
    for (const b of blinkers) b.o.scale.y = 1;
    lookAt(gaze.set(look.x * 3, 1.05 + look.y * 2.2, 5));
    if (now !== null) for (const b of blinkers) b.o.scale.y = openness(now, b.period);
    const stalk = mascot.parts.get('StalkPivot');
    if (stalk) stalk.rotation.z = -look.x * 0.12 + (now === null ? 0 : Math.sin(now * 1.1) * 0.03);
    if (ring && now !== null) {
      dots.forEach((d, i) => {
        const a = now * 0.5 + dotPhase[i];
        const r = 1.2 + (i % 2 ? 0.12 : -0.08);
        d.position.set(Math.cos(a) * r, Math.sin(a) * r, 0).applyQuaternion(ring.quaternion).add(ring.position);
      });
    }
  };

  const resize = (stage: Element) => {
    const { width, height } = stage.getBoundingClientRect();
    renderer.setSize(width, height, false);
    camera.aspect = width / Math.max(1, height);
    camera.updateProjectionMatrix();
  };

  return { canvas, renderer, camera, mascot, looks, pose, render: () => renderer.render(scene, camera), resize };
}
