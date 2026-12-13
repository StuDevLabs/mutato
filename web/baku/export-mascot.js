// Exports the mascot (built by build-mascot.js, open in the session) as a GLB for the web viewer.
// Outline shells stay out: the viewer draws its own outlines, and modifiers would drop the
// shape keys (morph targets).
const names = Array.from(D.collections.get('Mascot').all_objects).map((o) => o.name);
const res = await ba.asset.export({ path: params.out, objects: names, apply_modifiers: false });
return res;
