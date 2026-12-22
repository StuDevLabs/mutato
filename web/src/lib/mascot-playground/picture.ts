// The stage as a PNG: the 3D canvas over its CSS backdrop, with the pins on top.

interface Marker {
  /** Fractions of the stage, from the top left. */
  at: readonly [number, number];
  label: string;
}

/**
 * Paints one of the stage's backdrop pseudo-elements (mascot-hero.css) from its computed style, so
 * the picture follows the CSS: an ellipse filled with a closest-side radial gradient.
 */
function paintGlow(ctx: CanvasRenderingContext2D, stage: Element, pseudo: '::before' | '::after'): void {
  const css = getComputedStyle(stage, pseudo);
  const [left, top, width, height] = [css.left, css.top, css.width, css.height].map(parseFloat);
  const stops = [...css.backgroundImage.matchAll(/rgba?\(([^)]*)\)(?:\s+([\d.]+)%)?/g)].map(([, colour, at], i, all) => ({
    channels: colour.split(/[\s,/]+/).map(Number),
    at: at === undefined ? i / Math.max(1, all.length - 1) : Number(at) / 100,
  }));
  const scale = parseFloat(css.scale) || 1;
  ctx.save();
  ctx.globalAlpha = Number(css.opacity);
  ctx.translate(left + width / 2, top + height / 2);
  ctx.scale((scale * width) / 2, (scale * height) / 2);
  const gradient = ctx.createRadialGradient(0, 0, 0, 0, 0, 1);
  stops.forEach(({ channels: [r, g, b, a = 1], at }, i) => {
    // CSS fades to transparent keeping the colour; a canvas would fade through transparent's black.
    const [red, green, blue] = a === 0 && i ? stops[i - 1].channels : [r, g, b];
    gradient.addColorStop(at, `rgba(${red}, ${green}, ${blue}, ${a})`);
  });
  ctx.fillStyle = gradient;
  ctx.fillRect(-1, -1, 2, 2);
  ctx.restore();
}

/** Call it right after drawing the 3D canvas, which only keeps its picture until the next frame. */
export function takePicture(stage: Element, canvas: HTMLCanvasElement, markers: readonly Marker[]): Promise<Blob> {
  const picture = document.createElement('canvas');
  picture.width = canvas.width;
  picture.height = canvas.height;
  const size = stage.clientWidth;
  const ctx = picture.getContext('2d')!;
  ctx.scale(canvas.width / size, canvas.height / size);
  ctx.fillStyle = getComputedStyle(document.body).backgroundColor;
  ctx.fillRect(0, 0, size, size);
  paintGlow(ctx, stage, '::before');
  paintGlow(ctx, stage, '::after');
  ctx.drawImage(canvas, 0, 0, size, size);
  ctx.font = '700 13px system-ui, sans-serif';
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  for (const { at, label } of markers) {
    const [x, y] = [at[0] * size, at[1] * size];
    ctx.beginPath();
    ctx.arc(x, y, 12, 0, 2 * Math.PI);
    ctx.fillStyle = '#d9381e';
    ctx.fill();
    ctx.lineWidth = 2;
    ctx.strokeStyle = '#fff';
    ctx.stroke();
    ctx.fillStyle = '#fff';
    ctx.fillText(label, x, y + 1);
  }
  return new Promise((resolve, reject) => {
    picture.toBlob((blob) => (blob ? resolve(blob) : reject(new Error('the browser made no PNG'))), 'image/png');
  });
}
