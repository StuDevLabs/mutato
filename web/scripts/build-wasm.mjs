// @ts-check
// Publishes web/wasm/Mutato.Playground.Wasm.csproj into web/public/playground-wasm/, copies the
// worker shim, and packs the .NET 10 reference assemblies from the installed SDK into bcl-refs.zip.

import { execFileSync } from 'node:child_process';
import { cp, mkdir, readdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { deflateRawSync } from 'node:zlib';

const __dirname = dirname(fileURLToPath(import.meta.url));
const webRoot = resolve(__dirname, '..');
const wasmProjectDir = join(webRoot, 'wasm');
const wasmCsproj = join(wasmProjectDir, 'Mutato.Playground.Wasm.csproj');
const publishDir = join(wasmProjectDir, 'bin', 'publish');
const outDir = join(webRoot, 'public', 'playground-wasm');

function findDotnetBasePath() {
  const info = execFileSync('dotnet', ['--info'], { encoding: 'utf8' });
  const match = info.match(/Base Path:\s*(.+)/);
  if (!match) {
    throw new Error('Could not determine .NET SDK Base Path from `dotnet --info`');
  }
  return match[1].trim();
}

async function findNet10RefPackDir() {
  const sdkBase = findDotnetBasePath();
  // Base Path is <dotnetRoot>/sdk/<version>/ -> packs live at <dotnetRoot>/packs/Microsoft.NETCore.App.Ref/
  const dotnetRoot = resolve(sdkBase, '..', '..');
  const packRoot = join(dotnetRoot, 'packs', 'Microsoft.NETCore.App.Ref');
  const versions = (await readdir(packRoot))
    .filter((v) => v.startsWith('10.0.'))
    .sort((a, b) => {
      const pa = a.split('.').map((n) => parseInt(n, 10) || 0);
      const pb = b.split('.').map((n) => parseInt(n, 10) || 0);
      for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
        if ((pa[i] ?? 0) !== (pb[i] ?? 0)) return (pb[i] ?? 0) - (pa[i] ?? 0);
      }
      return 0;
    });

  for (const version of versions) {
    const candidate = join(packRoot, version, 'ref', 'net10.0');
    try {
      const s = await stat(candidate);
      if (s.isDirectory()) return candidate;
    } catch {
      // try next version
    }
  }

  throw new Error(`Could not locate Microsoft.NETCore.App.Ref 10.0.* under ${packRoot}`);
}

/** Standard CRC-32 table for ZIP archive creation with zero external dependencies. */
const crcTable = (() => {
  const table = new Uint32Array(256);
  for (let i = 0; i < 256; i++) {
    let c = i;
    for (let k = 0; k < 8; k++) {
      c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    }
    table[i] = c >>> 0;
  }
  return table;
})();

/** @param {Buffer} buf */
function crc32(buf) {
  let c = 0xffffffff;
  for (let i = 0; i < buf.length; i++) {
    c = crcTable[(c ^ buf[i]) & 0xff] ^ (c >>> 8);
  }
  return (c ^ 0xffffffff) >>> 0;
}

/**
 * Builds a minimal, standards-compliant ZIP archive (deflate level 9) from (name, data) pairs.
 * @param {Array<{ name: string, data: Buffer }>} entries
 */
function buildZip(entries) {
  /** @type {Buffer[]} */
  const localParts = [];
  /** @type {Buffer[]} */
  const centralParts = [];
  let offset = 0;

  for (const entry of entries) {
    const nameBuf = Buffer.from(entry.name, 'utf8');
    const compressed = deflateRawSync(entry.data, { level: 9 });
    const crc = crc32(entry.data);

    const localHeader = Buffer.alloc(30);
    localHeader.writeUInt32LE(0x04034b50, 0); // local file header signature
    localHeader.writeUInt16LE(20, 4); // version needed to extract (2.0)
    localHeader.writeUInt16LE(0, 6); // flags
    localHeader.writeUInt16LE(8, 8); // compression method: deflate
    localHeader.writeUInt16LE(0, 10); // mod time
    localHeader.writeUInt16LE(0, 12); // mod date
    localHeader.writeUInt32LE(crc, 14);
    localHeader.writeUInt32LE(compressed.length, 18);
    localHeader.writeUInt32LE(entry.data.length, 22);
    localHeader.writeUInt16LE(nameBuf.length, 26);
    localHeader.writeUInt16LE(0, 28); // extra field length

    localParts.push(localHeader, nameBuf, compressed);

    const centralHeader = Buffer.alloc(46);
    centralHeader.writeUInt32LE(0x02014b50, 0); // central file header signature
    centralHeader.writeUInt16LE(20, 4); // version made by
    centralHeader.writeUInt16LE(20, 6); // version needed
    centralHeader.writeUInt16LE(0, 8); // flags
    centralHeader.writeUInt16LE(8, 10); // deflate
    centralHeader.writeUInt16LE(0, 12); // mod time
    centralHeader.writeUInt16LE(0, 14); // mod date
    centralHeader.writeUInt32LE(crc, 16);
    centralHeader.writeUInt32LE(compressed.length, 20);
    centralHeader.writeUInt32LE(entry.data.length, 24);
    centralHeader.writeUInt16LE(nameBuf.length, 28);
    centralHeader.writeUInt16LE(0, 30); // extra length
    centralHeader.writeUInt16LE(0, 32); // comment length
    centralHeader.writeUInt16LE(0, 34); // disk start
    centralHeader.writeUInt16LE(0, 36); // internal attrs
    centralHeader.writeUInt32LE(0, 38); // external attrs
    centralHeader.writeUInt32LE(offset, 42);

    centralParts.push(centralHeader, nameBuf);
    offset += localHeader.length + nameBuf.length + compressed.length;
  }

  const centralDir = Buffer.concat(centralParts);
  const eocd = Buffer.alloc(22);
  eocd.writeUInt32LE(0x06054b50, 0); // end of central dir signature
  eocd.writeUInt16LE(0, 4); // disk number
  eocd.writeUInt16LE(0, 6); // start disk
  eocd.writeUInt16LE(entries.length, 8);
  eocd.writeUInt16LE(entries.length, 10);
  eocd.writeUInt32LE(centralDir.length, 12);
  eocd.writeUInt32LE(offset, 16);
  eocd.writeUInt16LE(0, 20); // comment length

  return Buffer.concat([...localParts, centralDir, eocd]);
}

async function main() {
  console.log('[playground-wasm] Publishing Mutato.Playground.Wasm…');
  await rm(publishDir, { recursive: true, force: true });
  execFileSync(
    'dotnet',
    ['publish', wasmCsproj, '-c', 'Release', '-o', publishDir, '--nologo'],
    { stdio: 'inherit' },
  );

  await rm(outDir, { recursive: true, force: true });
  await mkdir(outDir, { recursive: true });

  const frameworkSrc = join(publishDir, 'wwwroot', '_framework');
  const frameworkDst = join(outDir, '_framework');
  await cp(frameworkSrc, frameworkDst, { recursive: true });

  // Copy the browser worker entry alongside _framework/.
  await cp(join(wasmProjectDir, 'worker.js'), join(outDir, 'worker.js'));

  // Pack all .NET 10 reference DLLs into a single zip fetched once by the worker.
  const refDir = await findNet10RefPackDir();
  const dllNames = (await readdir(refDir))
    .filter((f) => f.endsWith('.dll'))
    .sort();
  const entries = await Promise.all(
    dllNames.map(async (name) => ({
      name,
      data: await readFile(join(refDir, name)),
    })),
  );
  const zipBuf = buildZip(entries);
  await writeFile(join(outDir, 'bcl-refs.zip'), zipBuf);

  const kb = (zipBuf.length / 1024).toFixed(0);
  console.log(
    `[playground-wasm] Ready in ${outDir} (${dllNames.length} BCL ref assemblies -> bcl-refs.zip, ${kb} KB)`,
  );
}

main().catch((err) => {
  console.error('[playground-wasm] Build failed:', err);
  process.exit(1);
});
