// One baku round: build the mascot in an empty scene, light it, frame it, save, render a still.
//   ba --session potato script --root "$PWD" --module_paths "$PWD" --params '{"out":"/abs/front.png"}' build-mascot.js
import { buildMascot } from './mascot.js';
import { buildProps } from './props.js';
import { cameraOnlyWorld } from './potato.js';
import { Vector } from 'mathutils';

await ba.session.reset({ width: 900, height: 1000, fps: 24 });
const scene = C.scene;
scene.render.engine = 'BLENDER_EEVEE';
scene.view_settings.view_transform = 'Standard';
const built = buildMascot({});
const props = buildProps(built);
// The mutant eye and the props only show when a mutation brings them on.
for (const n of ['MutantEye', 'MutantRim', 'MutantPupil', 'MutantGlint', ...props]) D.objects.get(n).hide_render = true;

cameraOnlyWorld('#fef4dc');

const sun = D.objects.new('Sun', D.lights.new('Sun', 'SUN'));
sun.data.energy = 1.0;
scene.collection.objects.link(sun);
// Key light from the upper left, in front: the shadow band falls on the lower right.
sun.rotation_euler = Vector([1, 1.2, -1.3]).to_track_quat('-Z', 'Y').to_euler();

const cam = D.objects.new('Cam', D.cameras.new('Cam'));
cam.data.lens = 85;
scene.collection.objects.link(cam);
scene.camera = cam;
cam.location = [0.05, -12, 1.0];
cam.rotation_euler = [Math.PI / 2, 0, 0];
await ba.camera.fit({ objects: built.parts, fill: 0.85, apply: true });

await ba.session.save({ path: params.blend });
const still = await ba.render.frame({ path: params.out });
return { parts: built.parts.length, luma: still.stats?.mean_luma };
