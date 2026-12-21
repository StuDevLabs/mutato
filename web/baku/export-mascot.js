// Exports the mascot (built by build-mascot.js, open in the session) as a GLB for the web viewer.
// Outline shells stay out: the viewer draws its own outlines, and modifiers would drop the
// shape keys (morph targets). Meshopt keeps the file small; the viewer loads the decoder for it.
const names = Array.from(D.collections.get('Mascot').all_objects).map((o) => o.name);
const res = await ba.asset.export({ path: params.out, objects: names, apply_modifiers: false, gltf_compression: 'meshopt' });
return res;
