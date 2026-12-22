import { execFileSync } from 'node:child_process';

/** The Chrome the image scripts drive: $CHROME, or the first one on PATH. */
export function findChrome() {
  if (process.env.CHROME) return process.env.CHROME;
  for (const c of ['google-chrome', 'google-chrome-stable', 'chromium', 'chromium-browser']) {
    try {
      execFileSync('which', [c], { stdio: 'ignore' });
      return c;
    } catch {}
  }
  throw new Error('No Chrome/Chromium on PATH; set CHROME=/path/to/chrome');
}
