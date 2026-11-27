import { cp, mkdir } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';

let api;
try { api = new URL(process.env.CLIPSHIFT_API_URL); } catch { /* A valid HTTPS endpoint is required. */ }
if (!api || api.protocol !== 'https:' || api.username || api.password || api.pathname !== '/' || api.search || api.hash) {
  throw new Error('Set CLIPSHIFT_API_URL to the HTTPS origin of the ClipShift server before building.');
}

const source = new URL('../web/public/', import.meta.url);
const output = new URL('./www/', import.meta.url);
await mkdir(output, { recursive: true });
await cp(source, output, { recursive: true, force: true });
await build({
  entryPoints: [fileURLToPath(new URL('./runtime.mjs', import.meta.url))],
  outfile: fileURLToPath(new URL('./www/runtime.js', import.meta.url)),
  define: { CLIPSHIFT_API_ORIGIN: JSON.stringify(api.origin) },
  bundle: true,
  minify: true,
  format: 'esm',
  target: ['safari15', 'chrome110'],
});
