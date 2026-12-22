// The mascot playground: any look, from any side, at any moment, with a way to say what is wrong
// with it. The page's state is one View (view.ts), kept in the address bar, so a reload or a pasted
// link shows the same thing.

import * as THREE from 'three';
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js';
import { createFigure } from '../mascot-hero/figure';
import { MUTATIONS, type Look } from '../mascot-hero/mutations';
import { prefersReducedMotion, renderLoop, webglAvailable } from '../mascot-hero/toon';
import { takePicture } from './picture';
import {
  decodeView,
  describe,
  describeCamera,
  encodeView,
  fromOrbit,
  HOME_ORBIT,
  homeView,
  isHome,
  toOrbit,
  writeFeedback,
  type Pin,
  type PinSighting,
  type Vec3,
  type View,
} from './view';

/** What scripts/mascot-shot.mjs drives the page through. */
export interface PlaygroundHandle {
  /** The stage as a PNG data URL. */
  picture(): Promise<string>;
  /** The feedback as "Copy notes" would copy it. */
  notes(): string;
}

declare global {
  interface Window {
    mascotPlayground?: PlaygroundHandle;
  }
}

/** As on the homepage (hero.ts): how long a look takes to come in, and to ease off, in seconds. */
const EASE_IN = 0.7;
const EASE_OFF = 0.6;
const STEP = 0.05;
const LOOKS = MUTATIONS.map((m) => m.look);

/** Whether a part and everything it hangs from is showing. */
function showing(o: THREE.Object3D | null): boolean {
  for (; o; o = o.parent) if (!o.visible) return false;
  return true;
}

export async function mountPlayground(host: HTMLElement): Promise<void> {
  const find = <T extends Element>(name: string) => host.querySelector<T>(`[data-mp="${name}"]`)!;
  const stage = find<HTMLElement>('stage');
  const message = find<HTMLElement>('message');
  if (!webglAvailable()) {
    message.textContent = 'This needs WebGL, and this browser has it switched off.';
    return;
  }

  const figure = await createFigure(host);
  const { canvas, camera, mascot } = figure;
  stage.prepend(canvas);
  const controls = new OrbitControls(camera, canvas);
  controls.minDistance = 1.5;
  controls.maxDistance = 25;

  let { time, playing, gaze, pins, note } = homeView();
  let speed = 1;
  let pinning = false;

  // ---- looks: each one ramps along the clock, so stepping the clock back runs a change backwards
  const ramps = new Map<Look, { from: number; to: number; start: number }>();
  const amount = (look: Look) => {
    const ramp = ramps.get(look);
    if (!ramp) return 0;
    const { from, to, start } = ramp;
    const length = to > from ? EASE_IN : EASE_OFF;
    const t = Math.min(1, Math.max(0, (time - start) / length));
    return from + (to - from) * t;
  };
  const isOn = (look: Look) => (ramps.get(look)?.to ?? 0) > 0;
  const hold = (look: Look, t: number) => ramps.set(look, { from: t, to: t, start: time });
  const send = (look: Look, to: 0 | 1) => {
    if (playing) ramps.set(look, { from: amount(look), to, start: time });
    else hold(look, to);
  };

  const currentTheme = () =>
    (document.documentElement.dataset.theme ?? (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')) as 'light' | 'dark';

  const currentView = (): View => ({
    looks: Object.fromEntries(LOOKS.map((look) => [look, amount(look)]).filter(([, t]) => t)),
    camera: { position: camera.position.toArray() as Vec3, target: controls.target.toArray() as Vec3 },
    time,
    playing,
    gaze,
    theme: currentTheme(),
    pins,
    note,
  });

  // ---- drawing
  const look = new THREE.Vector2();
  const point = new THREE.Vector3();
  const normal = new THREE.Vector3();
  const toCamera = new THREE.Vector3();
  const normalMatrix = new THREE.Matrix3();

  /** Where a pin is on screen now, or null if its part is not showing. */
  const sight = (pin: Pin): PinSighting | null => {
    const part = mascot.parts.get(pin.part) as THREE.Mesh | undefined;
    if (!part || !showing(part)) return null;
    part.updateWorldMatrix(true, false);
    part.localToWorld(point.fromArray(pin.at));
    normal.fromArray(pin.normal).applyNormalMatrix(normalMatrix.getNormalMatrix(part.matrixWorld));
    const facing = normal.dot(toCamera.copy(camera.position).sub(point)) > 0;
    const inScene = point.toArray().map((n) => Number(n.toFixed(3))) as unknown as Vec3;
    point.project(camera);
    const inPicture = [(point.x + 1) / 2, (1 - point.y) / 2].map((n) => Number(n.toFixed(3))) as unknown as [number, number];
    return { material: (part.material as THREE.Material).name, inScene, inPicture, facing };
  };

  const markers = find<HTMLElement>('markers');
  const placeMarkers = () => {
    pins.forEach((pin, i) => {
      const marker = markers.children[i] as HTMLElement;
      const seen = sight(pin);
      marker.hidden = !seen;
      if (!seen) return;
      marker.style.left = `${seen.inPicture[0] * 100}%`;
      marker.style.top = `${seen.inPicture[1] * 100}%`;
      marker.classList.toggle('is-behind', !seen.facing);
    });
  };

  const clock = find<HTMLOutputElement>('time');
  const draw = () => {
    for (const l of LOOKS) figure.looks.set(l, amount(l));
    figure.pose(time, look.set(...gaze));
    figure.render();
    placeMarkers();
    clock.textContent = `${time.toFixed(2)} s`;
    showAmounts();
  };
  const loop = renderLoop(stage, (_now, dt) => {
    if (playing) time += dt * speed;
    draw();
    return playing;
  });

  // The address bar follows, a moment after the last change: browsers limit how often it may.
  let saving = 0;
  const changed = () => {
    loop.wake();
    clearTimeout(saving);
    saving = window.setTimeout(() => {
      // While the clock runs, where the looks are heading: a reload shouldn't stop one halfway in.
      const view = currentView();
      if (playing) view.looks = Object.fromEntries(LOOKS.filter(isOn).map((l) => [l, ramps.get(l)!.to]));
      history.replaceState(null, '', `#${encodeView(view)}`);
      showNotes();
    }, 250);
  };

  // ---- controls: looks
  const lookButtons = [...host.querySelectorAll<HTMLButtonElement>('[data-look]')];
  const original = find<HTMLButtonElement>('original');
  const combine = find<HTMLInputElement>('combine');
  const replay = find<HTMLButtonElement>('replay');
  const amounts = [...host.querySelectorAll<HTMLElement>('[data-amount]')].map((row) => ({
    row,
    look: row.dataset.amount as Look,
    slider: row.querySelector('input')!,
    output: row.querySelector('output')!,
  }));
  const showAmounts = () => {
    for (const { look: l, slider, output } of amounts) {
      if (!isOn(l)) continue;
      const percent = Math.round(amount(l) * 100);
      if (Number(slider.value) !== percent) slider.value = String(percent);
      output.textContent = `${percent}%`;
    }
  };
  const showLooks = () => {
    for (const b of lookButtons) b.setAttribute('aria-pressed', String(isOn(b.dataset.look as Look)));
    for (const { row, look: l } of amounts) row.hidden = !isOn(l);
    const any = LOOKS.some(isOn);
    original.setAttribute('aria-pressed', String(!any));
    replay.disabled = !any;
    showAmounts();
  };
  const toggle = (l: Look | null) => {
    const on = l !== null && !isOn(l);
    for (const other of LOOKS) if (other !== l && isOn(other) && !(l && combine.checked)) send(other, 0);
    if (l) send(l, on ? 1 : 0);
    showLooks();
    changed();
  };
  for (const b of lookButtons) b.addEventListener('click', () => toggle(b.dataset.look as Look));
  original.addEventListener('click', () => toggle(null));
  for (const { slider, look: l } of amounts)
    slider.addEventListener('input', () => {
      // At 0 it would count as off, and its slider would go from under the pointer.
      hold(l, Math.max(0.001, Number(slider.value) / 100));
      changed();
    });

  // ---- controls: camera
  const seen = find<HTMLElement>('seen');
  const orbit = (['around', 'above', 'distance'] as const).map((name) => ({
    name,
    slider: find<HTMLInputElement>(name),
    output: find<HTMLOutputElement>(`${name}-value`),
  }));
  const cameraView = () => currentView().camera;
  const showCamera = () => {
    const now = cameraView();
    seen.textContent = describeCamera(now);
    // The floor shadow is painted behind the canvas, so it only sits right from the homepage's camera.
    host.classList.toggle('is-home', isHome(now));
    const values = toOrbit(now);
    for (const { name, slider, output } of orbit) {
      slider.value = String(values[name]);
      output.textContent = name === 'distance' ? values[name].toFixed(1) : `${Math.round(values[name])}°`;
    }
  };
  const moveCamera = ({ position, target }: View['camera']) => {
    camera.position.set(...position);
    controls.target.set(...target);
    controls.update();
    showCamera();
    changed();
  };
  controls.addEventListener('change', () => {
    showCamera();
    changed();
  });
  for (const { name, slider } of orbit)
    slider.addEventListener('input', () => {
      const now = cameraView();
      moveCamera(fromOrbit({ ...toOrbit(now), [name]: Number(slider.value) }, now.target));
    });
  for (const b of host.querySelectorAll<HTMLButtonElement>('[data-from]'))
    b.addEventListener('click', () => {
      const home = homeView().camera;
      if (b.dataset.from === 'home') return moveCamera(home);
      const [around, above = HOME_ORBIT.above] = b.dataset.from!.split(',').map(Number);
      moveCamera(fromOrbit({ ...HOME_ORBIT, around, above }, home.target));
    });

  // ---- controls: motion
  const play = find<HTMLButtonElement>('play');
  const setPlaying = (on: boolean) => {
    playing = on;
    play.textContent = on ? 'Pause' : 'Play';
    changed();
  };
  play.addEventListener('click', () => setPlaying(!playing));
  for (const [name, by] of [['back', -STEP], ['forward', STEP]] as const)
    find<HTMLButtonElement>(name).addEventListener('click', () => {
      time = Math.max(0, time + by);
      setPlaying(false);
    });
  find<HTMLSelectElement>('speed').addEventListener('change', (e) => {
    speed = Number((e.target as HTMLSelectElement).value);
  });
  replay.addEventListener('click', () => {
    for (const l of LOOKS) if (isOn(l)) ramps.set(l, { from: 0, to: 1, start: time });
    setPlaying(true);
  });
  const gazeSliders = [find<HTMLInputElement>('gaze-across'), find<HTMLInputElement>('gaze-up')];
  const setGaze = (to: View['gaze']) => {
    gaze = to;
    gazeSliders.forEach((s, i) => (s.value = String(gaze[i])));
    changed();
  };
  for (const s of gazeSliders) s.addEventListener('input', () => setGaze([Number(gazeSliders[0].value), Number(gazeSliders[1].value)]));
  find<HTMLButtonElement>('gaze-ahead').addEventListener('click', () => setGaze([0, 0]));
  find<HTMLInputElement>('actual-size').addEventListener('change', (e) => {
    stage.classList.toggle('is-actual-size', (e.target as HTMLInputElement).checked);
  });

  // ---- pins
  const addPin = find<HTMLButtonElement>('add-pin');
  const pinList = find<HTMLElement>('pins');
  const pinRow = find<HTMLTemplateElement>('pin-row');
  const setPinning = (on: boolean) => {
    pinning = on;
    addPin.setAttribute('aria-pressed', String(on));
    canvas.style.cursor = on ? 'crosshair' : 'grab';
    message.textContent = on ? 'Tap the spot on the potato.' : '';
  };
  const showPins = () => {
    markers.replaceChildren(
      ...pins.map((_pin, i) => {
        const marker = document.createElement('span');
        marker.className = 'mp-marker';
        marker.textContent = String(i + 1);
        return marker;
      }),
    );
    pinList.replaceChildren(
      ...pins.map((pin, i) => {
        const row = pinRow.content.firstElementChild!.cloneNode(true) as HTMLElement;
        row.querySelector('[data-number]')!.textContent = String(i + 1);
        row.querySelector('[data-part]')!.textContent = pin.part;
        const input = row.querySelector('input')!;
        input.value = pin.text;
        input.setAttribute('aria-label', `What about pin ${i + 1}, on ${pin.part}?`);
        input.addEventListener('input', () => {
          pin.text = input.value;
          changed();
        });
        const remove = row.querySelector('button')!;
        remove.setAttribute('aria-label', `Remove pin ${i + 1}`);
        remove.addEventListener('click', () => {
          pins = pins.filter((p) => p !== pin);
          showPins();
          changed();
        });
        return row;
      }),
    );
  };
  addPin.addEventListener('click', () => setPinning(!pinning));

  const raycaster = new THREE.Raycaster();
  let pressed = { x: 0, y: 0 };
  canvas.addEventListener('pointerdown', (e) => (pressed = { x: e.clientX, y: e.clientY }));
  canvas.addEventListener('click', (e) => {
    // The click that ends a drag is no tap.
    if (!pinning || Math.hypot(e.clientX - pressed.x, e.clientY - pressed.y) > 6) return;
    const box = canvas.getBoundingClientRect();
    raycaster.setFromCamera(
      new THREE.Vector2(((e.clientX - box.left) / box.width) * 2 - 1, 1 - ((e.clientY - box.top) / box.height) * 2),
      camera,
    );
    const hit = raycaster.intersectObject(mascot.root, true).find((h) => !h.object.name.endsWith('__outline') && showing(h.object));
    if (!hit?.face) {
      message.textContent = 'That missed the potato. Tap a part of it.';
      return;
    }
    const at = hit.object.worldToLocal(hit.point.clone()).toArray() as Vec3;
    pins = [...pins, { part: hit.object.name, at, normal: hit.face.normal.toArray() as Vec3, text: '' }];
    setPinning(false);
    setPlaying(false);
    showPins();
    pinList.querySelector<HTMLInputElement>('li:last-child input')?.focus({ preventScroll: true });
  });

  // ---- feedback
  const noteBox = find<HTMLTextAreaElement>('note');
  const preview = find<HTMLElement>('preview');
  const copied = find<HTMLElement>('copied');
  noteBox.addEventListener('input', () => {
    note = noteBox.value;
    changed();
  });
  const notes = () => {
    const view = currentView();
    // The link shows this one moment, whether or not the clock is running here.
    const link = `${location.origin}${location.pathname}#${encodeView({ ...view, playing: false })}`;
    return writeFeedback(
      link,
      describe(view, {
        build: host.dataset.build ?? '',
        stage: { size: stage.clientWidth, pixelRatio: figure.renderer.getPixelRatio() },
        browser: navigator.userAgent,
        sightings: pins.map(sight),
      }),
    );
  };
  const showNotes = () => {
    const text = notes();
    // Setting it again would drop what is selected in it.
    if (preview.textContent !== text) preview.textContent = text;
  };
  const picture = () => {
    draw();
    const placed = pins.flatMap((pin, i) => {
      const at = sight(pin);
      return at?.facing ? [{ at: at.inPicture, label: String(i + 1) }] : [];
    });
    return takePicture(stage, canvas, placed);
  };
  const download = async (blob: Blob) => {
    const link = document.createElement('a');
    link.href = URL.createObjectURL(blob);
    link.download = 'mascot.png';
    link.click();
    setTimeout(() => URL.revokeObjectURL(link.href), 10_000);
  };

  // Copying stops the clock, so the picture and the notes are of the same moment.
  find<HTMLButtonElement>('copy-picture').addEventListener('click', async () => {
    setPlaying(false);
    const blob = picture();
    try {
      // Safari only allows the copy if it is asked for before the picture is ready.
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': blob })]);
      copied.textContent = 'Picture copied. Paste it, then copy the notes.';
    } catch {
      await download(await blob);
      copied.textContent = 'The browser wouldn’t copy the picture here, so it was downloaded instead.';
    }
  });
  find<HTMLButtonElement>('save-picture').addEventListener('click', async () => {
    setPlaying(false);
    await download(await picture());
    copied.textContent = 'Picture downloaded.';
  });
  find<HTMLButtonElement>('copy-notes').addEventListener('click', async () => {
    setPlaying(false);
    showNotes();
    try {
      await navigator.clipboard.writeText(notes());
      copied.textContent = 'Notes copied. Paste them with the picture.';
    } catch {
      // Without HTTPS a page only gets the old way: copying what is selected.
      find<HTMLDetailsElement>('preview-box').open = true;
      getSelection()?.selectAllChildren(preview);
      copied.textContent = document.execCommand('copy')
        ? 'Notes copied. Paste them with the picture.'
        : 'This browser won’t copy from here. The notes are selected below; copy them from there.';
    }
  });

  // ---- start, and start over
  const apply = (view: View) => {
    ({ time, gaze, pins, note } = view);
    ramps.clear();
    for (const l of LOOKS) if (view.looks[l]) hold(l, view.looks[l]);
    combine.checked = Object.keys(view.looks).length > 1;
    noteBox.value = note;
    copied.textContent = '';
    showPins();
    showLooks();
    setPinning(false);
    setGaze(gaze);
    moveCamera(view.camera);
    setPlaying(view.playing);
  };
  const fresh = (): View => ({ ...homeView(), playing: !prefersReducedMotion() });
  find<HTMLButtonElement>('start-over').addEventListener('click', () => apply(fresh()));
  // A link pasted over this one only changes the hash, which loads nothing by itself. The skip
  // link's hash is no view.
  const isView = (hash: string) => new URLSearchParams(hash.slice(1)).has('cam');
  window.addEventListener('hashchange', () => {
    if (isView(location.hash)) location.reload();
  });
  new MutationObserver(changed).observe(document.documentElement, { attributeFilter: ['data-theme'] });

  new ResizeObserver(() => {
    figure.resize(stage);
    loop.wake();
  }).observe(stage);
  figure.resize(stage);
  apply(location.hash.length > 1 ? decodeView(location.hash) : fresh());
  draw();
  host.classList.add('is-ready');

  window.mascotPlayground = {
    picture: async () => {
      const blob = await picture();
      return new Promise((resolve) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result as string);
        reader.readAsDataURL(blob);
      });
    },
    notes,
  };
}
