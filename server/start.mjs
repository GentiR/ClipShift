import { randomUUID } from 'node:crypto';
import { spawn } from 'node:child_process';
import { createReadStream } from 'node:fs';
import { mkdir, mkdtemp, readFile, readdir, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { basename, join, resolve } from 'node:path';
import { pipeline } from 'node:stream/promises';
import { normalizeYouTubeUrl, resolutions } from '../web/public/youtube.mjs';
import { convert } from './converter.mjs';

const readyFor = 20 * 60 * 1000;
const defaultAudioBitrate = 192;
const audioBitrates = [128, defaultAudioBitrate, 320];
const assets = new Map([
  ['/', ['index.html', 'text/html; charset=utf-8']],
  ['/index.html', ['index.html', 'text/html; charset=utf-8']],
  ['/styles.css', ['styles.css', 'text/css; charset=utf-8']],
  ['/bootstrap.js', ['bootstrap.js', 'text/javascript; charset=utf-8']],
  ['/app.js', ['app.js', 'text/javascript; charset=utf-8']],
  ['/runtime.js', ['runtime.js', 'text/javascript; charset=utf-8']],
  ['/youtube.mjs', ['youtube.mjs', 'text/javascript; charset=utf-8']],
  ['/assets/logo.png', ['assets/logo.png', 'image/png']],
]);
const web = new URL('../web/public/', import.meta.url);
const root = await mkdtemp(join(resolve(process.env.CLIPSHIFT_TMP || tmpdir()), 'clipshift-'));
const jobs = new Map();
const origins = new Set(['https://localhost', 'capacitor://localhost']);
const jobRoute = /^\/api\/jobs\/([a-f\d-]{36})(\/file)?$/;

function json(response, status, body) {
  response.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
  response.end(JSON.stringify(body));
}

function failure(status, message) { return Object.assign(new Error(message), { status }); }

async function readInput(request) {
  if (!/^application\/json(?:;|$)/i.test(request.headers['content-type'] || '')) {
    throw failure(415, 'Send the conversion options as JSON.');
  }
  let size = 0;
  const chunks = [];
  for await (const chunk of request.iterator({ destroyOnReturn: false })) {
    size += chunk.length;
    if (size > 4096) throw failure(413, 'The conversion request is too large.');
    chunks.push(chunk);
  }
  try { return JSON.parse(Buffer.concat(chunks).toString('utf8')); }
  catch { throw failure(400, 'The conversion request is invalid.'); }
}

async function cleanFolder(job) {
  await rm(job.folder, { recursive: true, force: true, maxRetries: 2 });
}

async function execute(job) {
  try {
    await mkdir(job.folder);
    const result = await convert(job);
    for (const entry of await readdir(job.folder)) {
      if (entry !== basename(result.file)) await rm(join(job.folder, entry), { force: true, recursive: true });
    }
    job.control.signal.throwIfAborted();
    Object.assign(job, result, { state: 'done', message: 'File ready', expires: Date.now() + readyFor });
  } catch (error) {
    if (job.state !== 'canceled') {
      job.state = 'failed';
      job.message = error.code === 'ENOENT' ? 'A conversion tool is unavailable on the server.' :
        error.diagnostics !== undefined ? 'Could not convert this video. It may be unavailable or restricted.' : error.message;
      if (error.diagnostics) console.error(`[${job.id}] ${error.diagnostics}`);
    }
    job.expires = Date.now() + 2 * 60 * 1000;
    try { await cleanFolder(job); }
    catch (cleanupError) { console.error(`[${job.id}] Temporary files: ${cleanupError.message}`); }
  }
}

function cancel(job) {
  job.state = 'canceled';
  job.message = 'Conversion canceled.';
  job.control.abort(new Error(job.message));
}

function expire() {
  for (const job of jobs.values()) {
    if (job.pending || job.readers || !job.expires || job.expires > Date.now() || job.cleaning) continue;
    job.cleaning = true;
    cleanFolder(job).then(() => jobs.delete(job.id)).catch(error => {
      job.cleaning = false;
      console.error(`[${job.id}] Temporary files: ${error.message}`);
    });
  }
}

function rangeFrom(value, size) {
  if (!value) return null;
  const match = /^bytes=(\d*)-(\d*)$/.exec(value);
  if (!match || (!match[1] && !match[2])) return false;
  const end = match[1] && match[2] ? Math.min(Number(match[2]), size - 1) : size - 1;
  const start = match[1] ? Number(match[1]) : Math.max(0, size - Number(match[2]));
  return Number.isSafeInteger(start) && start <= end ? { start, end } : false;
}

async function sendFile(request, response, job) {
  if (job.state !== 'done') throw failure(409, 'This file is not ready to download yet.');
  const range = rangeFrom(request.headers.range, job.size);
  if (range === false) { response.writeHead(416, { 'Content-Range': `bytes */${job.size}` }); response.end(); return; }
  const name = encodeURIComponent(job.filename).replace(/['()*]/g, char => `%${char.charCodeAt(0).toString(16).toUpperCase()}`);
  const headers = {
    'Content-Type': job.format === 'mp3' ? 'audio/mpeg' : 'video/mp4',
    'Content-Disposition': `attachment; filename="clipshift.${job.format}"; filename*=UTF-8''${name}`,
    'Content-Length': range ? range.end - range.start + 1 : job.size,
    'Accept-Ranges': 'bytes', 'Cache-Control': 'private, no-store',
  };
  if (range) headers['Content-Range'] = `bytes ${range.start}-${range.end}/${job.size}`;
  response.writeHead(range ? 206 : 200, headers);
  if (request.method === 'HEAD') { response.end(); return; }
  job.readers++;
  try { await pipeline(createReadStream(job.file, range || undefined), response); }
  catch (error) { if (!['ERR_STREAM_PREMATURE_CLOSE', 'ECONNRESET'].includes(error.code)) throw error; }
  finally { job.readers--; }
}

function applyOrigin(request, response) {
  const origin = request.headers.origin;
  if (!origin) return;
  if (origins.has(origin)) {
    response.setHeader('Access-Control-Allow-Origin', origin);
    response.setHeader('Vary', 'Origin');
    response.setHeader('Access-Control-Allow-Methods', 'GET, HEAD, POST, DELETE, OPTIONS');
    response.setHeader('Access-Control-Allow-Headers', 'Content-Type, Range');
    return;
  }
  let ownOrigin = false;
  try { ownOrigin = new URL(origin).host === request.headers.host; } catch { /* Reject invalid origins. */ }
  if (!ownOrigin) throw failure(403, 'This origin cannot access the conversion service.');
}

async function handle(request, response) {
  const { pathname } = new URL(request.url, 'http://localhost');
  response.setHeader('X-Content-Type-Options', 'nosniff');
  if (pathname.startsWith('/api/')) applyOrigin(request, response);
  if (request.method === 'OPTIONS' && pathname.startsWith('/api/')) { response.writeHead(204); response.end(); return; }

  if (pathname === '/api/jobs' && request.method === 'POST') {
    const options = await readInput(request);
    const url = normalizeYouTubeUrl(options?.url);
    const { format, resolution, bitrate = defaultAudioBitrate } = options ?? {};
    if (!url || !['mp3', 'mp4'].includes(format) || (format === 'mp4' && !resolutions.includes(resolution))) {
      throw failure(400, 'Choose a valid YouTube video link, format, and resolution.');
    }
    if (format === 'mp3' && !audioBitrates.includes(bitrate)) {
      throw failure(400, 'Choose an MP3 audio quality of 128, 192, or 320 kbps.');
    }
    expire();
    if (jobs.size >= 12 || [...jobs.values()].filter(job => job.pending).length >= 2) {
      throw failure(503, 'The conversion server is busy. Try again shortly.');
    }
    const id = randomUUID();
    const job = {
      id, url, format, resolution: format === 'mp3' ? 0 : resolution, bitrate,
      folder: join(root, id), control: new AbortController(), readers: 0,
      state: 'running', message: 'Starting conversion…', percent: null,
    };
    jobs.set(id, job);
    job.pending = execute(job).finally(() => { job.pending = null; });
    json(response, 202, { id });
    return;
  }

  const route = jobRoute.exec(pathname);
  if (route) {
    const job = jobs.get(route[1]);
    if (!job || (job.expires && job.expires <= Date.now())) throw failure(404, 'This conversion has expired or does not exist.');
    if (route[2] && ['GET', 'HEAD'].includes(request.method)) { await sendFile(request, response, job); return; }
    if (!route[2] && request.method === 'GET') {
      json(response, 200, { state: job.state, message: job.message, percent: job.percent,
        downloadSpeed: job.downloadSpeed, filename: job.filename });
      return;
    }
    if (!route[2] && request.method === 'DELETE') {
      if (job.state !== 'running') throw failure(409, 'This conversion has already finished.');
      cancel(job);
      json(response, 200, { state: job.state });
      return;
    }
  }

  const asset = assets.get(pathname);
  if (asset && ['GET', 'HEAD'].includes(request.method)) {
    const content = await readFile(new URL(asset[0], web));
    response.writeHead(200, {
      'Content-Type': asset[1], 'Content-Length': content.length,
      'Content-Security-Policy': "default-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'",
    });
    response.end(request.method === 'HEAD' ? undefined : content);
    return;
  }
  throw failure(404, 'Page not found.');
}

const server = createServer({ requestTimeout: 30_000 }, (request, response) => {
  handle(request, response).catch(error => {
    request.resume();
    if (!error.status) console.error(error);
    if (!response.headersSent) json(response, error.status || 500, { error: error.status ? error.message : 'The conversion server encountered an error.' });
    else response.destroy();
  });
});
const timer = setInterval(expire, 30_000);
timer.unref();
const host = process.env.HOST || '127.0.0.1';
const port = Number(process.env.PORT || 4173);
server.once('error', async error => {
  console.error(error.code === 'EADDRINUSE' ? `Port ${port} is already in use. If ClipShift is running, open http://${host}:${port}/.` : error.message);
  await rm(root, { recursive: true, force: true });
  process.exitCode = 1;
});
server.listen(port, host, () => {
  const url = `http://${host}:${server.address().port}/`;
  console.log(`ClipShift listening at ${url}`);
  if (process.argv.includes('--open') && process.platform === 'win32') {
    const launcher = join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'rundll32.exe');
    const browser = spawn(launcher, ['url.dll,FileProtocolHandler', url], { stdio: 'ignore', windowsHide: true });
    browser.once('error', () => console.log(`Open ${url} in your browser.`));
    browser.unref();
  }
});

function stop() {
  clearInterval(timer);
  for (const job of jobs.values()) if (job.state === 'running') cancel(job);
  server.close(async () => {
    await Promise.allSettled([...jobs.values()].map(job => job.pending));
    await rm(root, { recursive: true, force: true, maxRetries: 2 });
  });
  server.closeAllConnections();
}
process.once('SIGINT', stop);
process.once('SIGTERM', stop);
