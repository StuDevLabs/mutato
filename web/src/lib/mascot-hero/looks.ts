// How each mutation looks on the potato. Several can be on it at once (one easing off while the
// next comes in) and some move the same parts, so a look never moves a part itself: hero.ts sets
// how far into each look the potato is, and `apply` poses every part from all of them together.

import * as THREE from 'three';
import { createBlower } from './blower';
import type { Look } from './mutations';
import { ease, setKey, type Mascot } from './toon';

export interface Looks {
  /** Puts the potato `t` of the way into a look (0 = original, 1 = mutated). */
  set(look: Look, t: number): void;
  /**
   * Poses the potato. `now` drives what keeps moving (the rotor, the hover, the drift, the party
   * blower, the snowman's wave); null holds it still. Returns how alive the potato is: 1, down to 0
   * for a plain potato.
   */
  apply(now: number | null): number;
}

export interface LookHooks {
  /** Colours the skin: how much it glows green, dulls to a plain potato's brown, and turns to snow. */
  skin(glow: number, plain: number, frozen: number): void;
  /** How high the potato hovers over its shadow, 0 to 1. */
  lift(t: number): void;
}

/** What a plain potato lacks, but for what `apply` scales itself (sprouts, stalk, cheeks, smile). */
const FEATURES = ['Eye', 'EyeRim', 'Pupil', 'Glint', 'Ring', 'Dot0', 'Dot1', 'Dot2', 'Dot3'];
const MUTANT_EYE = ['MutantEye', 'MutantRim', 'MutantPupil', 'MutantGlint'];
/** The sprouts on top of the head, which headgear covers. */
const TOP_LEAVES = 2;
const HOVER = 0.36;
const DRIFT = 0.26;
/** The plain potato: the body squashed long and low, dropped to the floor and tipped a little. */
const PLAIN = { scale: new THREE.Vector3(1.22, 0.8, 1), drop: -0.5, tip: -0.13 };
/** The snowman: the potato shrunk to its head and lifted onto a snowball, which stands on the floor. */
const SNOWMAN = { scale: 0.66, rise: 0.83, floor: -0.3 };
const SHADES_DROP = 1.3;
/** The middle of the mouth, across the face. */
const MOUTH_X = 0.04;

const clamp = (t: number) => Math.min(1, Math.max(0, t));
/** The part of `t` between `from` and `to`, as 0 to 1. */
const span = (t: number, from: number, to: number) => clamp((t - from) / (to - from));

/** `flip` is the group that turns the mascot over around its middle. */
export function createLooks(mascot: Mascot, flip: THREE.Object3D, hooks: LookHooks): Looks {
  const { parts, root } = mascot;
  const amounts = new Map<Look, number>();
  const amount = (look: Look) => amounts.get(look) ?? 0;

  const ground = root.position.y;
  const tip = parts.get('StalkTip');
  const tipDroop = parts.get('StalkTipDroop');
  const tipRest = tip && { p: tip.position.clone(), q: tip.quaternion.clone() };
  const leaves = [0, 1, 2, 3].flatMap((i) => {
    const o = parts.get(`LeafPivot${i}`);
    return o ? [{ o, i }] : [];
  });
  const leafDrop = new THREE.Vector3();
  const body = parts.get('Body');
  const bodyRest = body?.position.clone();
  const smile = parts.get('Smile');
  const smileRest = smile?.position.clone();
  const mouth = parts.get('BlowerMount')?.position.clone().setX(MOUTH_X);
  const upright = new THREE.Vector3(1, 1, 1);
  const blower = createBlower(mascot);
  const shades = parts.get('ShadesMount');
  const shadesRest = shades?.position.clone();

  /** Scales a part, hiding it once it is too small to see. */
  const grow = (name: string, s: number) => {
    const o = parts.get(name);
    if (!o) return;
    o.visible = s > 0.001;
    o.scale.setScalar(Math.max(0.001, s));
  };
  const hide = (name: string, hidden: boolean) => {
    const o = parts.get(name);
    if (o) o.visible = !hidden;
  };

  const apply = (now: number | null) => {
    const santa = amount('santa');
    const crown = amount('crown');
    const copter = amount('copter');
    const astronaut = amount('astronaut');
    const newYear = amount('newYear');
    const snowman = amount('snowman');
    // The features shrink into the body, then the body slumps into a plain potato.
    const spud = amount('spud');
    const alive = 1 - ease.inOut(span(spud, 0, 0.55));
    const plain = ease.inOut(span(spud, 0.3, 1));

    // ---- the face
    for (const name of FEATURES) grow(name, alive);
    // The snowman goes without the ring, which would run across its mouth.
    grow('Ring', alive * (1 - ease.inOut(span(snowman, 0, 0.5))));
    for (const name of ['CheekL', 'CheekR', 'StalkPivot']) grow(name, alive);
    for (const name of MUTANT_EYE) grow(name, ease.outBack(amount('secondEye')));
    setKey(mascot, 'Frown', ease.inOut(amount('frown')));
    if (shades && shadesRest) {
      // They drop in from above and land on the eye.
      const t = amount('shades');
      grow('ShadesMount', span(t, 0, 0.2));
      shades.position.copy(shadesRest);
      shades.position.y += SHADES_DROP * (1 - ease.outBounce(t));
    }

    grow('Smile', alive);
    // The smile's origin is not in the mouth: this shrinks it to the middle of the mouth.
    if (smile && smileRest && mouth) smile.position.lerpVectors(mouth, smileRest, smile.scale.x);
    blower.apply(ease.outBack(span(newYear, 0.35, 0.8)), now);

    // ---- the body
    // The jacket goes on, then its sleeves shoot out along the sprouts.
    const jacket = amount('jacket');
    grow('JacketMount', ease.outBack(span(jacket, 0, 0.65)));
    for (const name of ['Sleeve2', 'Sleeve3']) grow(name, ease.outBack(span(jacket, 0.4, 1)));
    setKey(mascot, 'Boxy', ease.outBack(amount('box')));
    setKey(mascot, 'Spiky', ease.outBack(amount('spikes')));
    hooks.skin(ease.inOut(amount('glow')), plain, ease.inOut(span(snowman, 0, 0.5)));
    if (body && bodyRest) {
      body.scale.lerpVectors(upright, PLAIN.scale, plain);
      body.position.copy(bodyRest);
      body.position.y += PLAIN.drop * plain;
      body.rotation.z = PLAIN.tip * plain;
    }
    // The marks start under the skin and surface through it.
    const marks = parts.get('SpudMarks');
    if (marks) {
      marks.visible = plain > 0.2;
      marks.scale.setScalar(0.9 + 0.1 * span(plain, 0.2, 1));
    }

    // ---- the head. The Santa hat's bobble is the stalk eye, drooped; the stalk is inside it.
    const droop = Math.max(ease.outBack(amount('droop')), ease.outBack(santa));
    setKey(mascot, 'Droop', droop);
    if (tip && tipDroop && tipRest) {
      tip.position.lerpVectors(tipRest.p, tipDroop.position, droop);
      tip.quaternion.slerpQuaternions(tipRest.q, tipDroop.quaternion, droop);
    }
    hide('Stalk', santa > 0.6);
    grow('SantaMount', ease.outBack(santa));
    grow('PartyHatMount', ease.outBack(span(newYear, 0, 0.7)));
    grow('CrownMount', ease.outBack(crown));
    grow('RotorMount', ease.outBack(span(copter, 0, 0.6)));
    const suit = ease.outBack(span(astronaut, 0, 0.7));
    grow('SpaceMount', suit);
    grow('BubbleMount', suit);
    if (tip) parts.get('BubbleMount')?.position.copy(tip.position);
    const rotor = parts.get('Rotor');
    if (rotor) rotor.rotation.y = (now ?? 0) * 17;

    // ---- the snowman's things go on once the potato is on its snowball
    grow('TopHatMount', ease.outBack(span(snowman, 0.35, 0.9)));
    grow('ScarfMount', ease.outBack(span(snowman, 0.3, 0.8)));
    grow('CarrotMount', ease.outBack(span(snowman, 0.5, 1)));
    [-1, 1].forEach((side, i) => {
      grow(`TwigMount${i}`, ease.outBack(span(snowman, 0.5, 1)));
      const twig = parts.get(`TwigMount${i}`);
      // One arm waves; the other only sways.
      if (twig) twig.rotation.z = now === null ? 0 : side * (i ? 0.16 + 0.2 * Math.sin(now * 5) : 0.05 * Math.sin(now * 1.3));
    });

    // ---- the leaves fall off one by one, or tuck away under what goes on top
    const covered = clamp(2 * Math.max(santa, crown, copter, astronaut, snowman));
    const armed = clamp(2 * snowman);
    const hatted = clamp(2 * newYear);
    for (const { o, i } of leaves) {
      const k = clamp(amount('bald') * 1.4 - i * 0.1);
      // Added to where the body keys above have just put the sprout.
      o.position.add(leafDrop.set(0, -2.2 * k * k, 0.3 * k));
      o.rotation.x = 2 * k;
      // The party hat sits on the first sprout alone.
      const under = i < TOP_LEAVES ? Math.max(covered, i === 0 ? hatted : 0) : armed;
      o.scale.setScalar(Math.max(0.0001, (1 - k) * (1 - under) * alive));
    }

    // ---- all of it
    // The copter hovers and bobs; the astronaut drifts, weightless, turning slowly either way.
    const flown = ease.inOut(span(copter, 0.3, 1));
    const adrift = ease.inOut(span(astronaut, 0.3, 1));
    const bob = now === null ? 0 : flown * 0.05 * Math.sin(now * 2.6) + adrift * 0.09 * Math.sin(now * 0.9);
    const stacked = ease.outBack(span(snowman, 0, 0.7));
    const size = 1 + (SNOWMAN.scale - 1) * stacked;
    root.scale.setScalar(size);
    root.position.y = ground + HOVER * flown + DRIFT * adrift + SNOWMAN.rise * stacked + bob;
    // The snowball grows up from the floor, whatever the potato is doing above it.
    grow('SnowMount', stacked);
    const ball = parts.get('SnowMount');
    if (ball) ball.position.y = (ground + SNOWMAN.floor - root.position.y) / size;
    flip.rotation.z = Math.PI * ease.outBack(amount('upsideDown')) + adrift * 0.2 * (now === null ? 1 : Math.sin(now * 0.6));
    hooks.lift(Math.max(flown, adrift));
    return alive;
  };

  return { set: (look, t) => void amounts.set(look, t), apply };
}
