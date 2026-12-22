import assert from 'node:assert/strict';
import { test } from 'node:test';
import { decodeView, describe, describeCamera, encodeView, fromOrbit, homeView, toOrbit, writeFeedback } from './mascot-playground/view.ts';

const view = {
  looks: { crown: 1, box: 0.5 },
  camera: { position: [5.727, 1.15, 5.727], target: [0, 1.05, 0] },
  time: 3.217,
  playing: true,
  gaze: [0.5, -0.25],
  theme: 'dark',
  pins: [
    { part: 'Crown', at: [0.1, 0.2, -0.3], normal: [0, 1, 0], text: 'too far back ~ maybe 10%, & tilted #1' },
    { part: 'Eye', at: [0, 0, 1], normal: [0, 0, 1], text: '' },
  ],
  note: 'Lift it:\n“just a bit” [ 1, 2 ]',
};

test('a link brings the whole view back', () => {
  assert.deepEqual(decodeView(`#${encodeView(view)}`), view);
  assert.deepEqual(decodeView(encodeView(homeView())), homeView());
});

test('a link reads as what it shows', () => {
  assert.match(encodeView(view), /^looks=crown,box:0\.5&cam=5\.727,1\.15,5\.727,0,1\.05,0&t=3\.217&/);
});

test('a broken link falls back to the homepage’s view, part by part', () => {
  assert.deepEqual(decodeView(''), homeView());
  assert.deepEqual(decodeView('#main'), homeView());
  assert.deepEqual(
    decodeView('#looks=nope,crown:x,box:7,spikes:-1&cam=1,2,3&t=-4&gaze=9,,&theme=red&pin=Eye~1,2~0,0,1~hi&note=ok'),
    { ...homeView(), looks: { box: 1 }, note: 'ok' },
  );
  // A camera sitting on its target looks nowhere.
  assert.deepEqual(decodeView('#cam=1,1,1,1,1,1').camera, homeView().camera);
  assert.deepEqual(decodeView('#gaze=9,-9').gaze, [1.3, -1.3]);
});

test('the camera goes to angles and back', () => {
  const orbit = { around: -120, above: 35, distance: 5 };
  const back = toOrbit(fromOrbit(orbit, [0, 1.05, 0]));
  for (const key of Object.keys(orbit)) assert.ok(Math.abs(back[key] - orbit[key]) < 1e-9, key);
});

test('the camera is described against the homepage’s', () => {
  const home = homeView().camera;
  const at = (changes) => describeCamera(fromOrbit({ ...toOrbit(home), ...changes }, home.target));
  assert.equal(describeCamera(home), 'as on the homepage');
  assert.equal(at({ around: 45 }), '45° round to the viewer’s right');
  assert.equal(at({ around: -90, above: 30.7, distance: 4.05 }), '90° round to the viewer’s left, 30° higher, 2.0× closer');
  assert.equal(at({ around: 180 }), 'from behind');
  assert.equal(describeCamera({ position: [1, 1.15, 8.1], target: [1, 1.05, 0] }), 'from the front, off centre');
});

test('the notes carry the note, the link and JSON that parses back', () => {
  const sighting = { material: 'Gold', inScene: [0, 2, 0], inPicture: [0.5, 0.2], facing: true };
  const feedback = describe(view, {
    build: 'abc',
    stage: { size: 700, pixelRatio: 2 },
    browser: 'node',
    sightings: [sighting, null],
  });
  const text = writeFeedback('https://example.test/#x', feedback);
  assert.ok(text.startsWith(`Mascot feedback: ${view.note}\n\nSame view: https://example.test/#x\n`));
  const json = /```json\n([\s\S]*)\n```/.exec(text)[1];
  assert.deepEqual(JSON.parse(json), JSON.parse(JSON.stringify(feedback)));
  assert.match(json, /"at": \[0\.1, 0\.2, -0\.3\]/);
  assert.equal(feedback.pins[0].material, 'Gold');
  assert.equal(feedback.pins[1].material, undefined);
});
