import { normalizeYouTubeUrl } from './youtube.mjs';
import { apiBase, readClipboard, saveFile, saveLabel } from './runtime.js';

const byId = id => document.getElementById(id);
const form = byId('converter');
const link = byId('link');
const quality = byId('quality');
const bitrate = byId('bitrate');
const submit = byId('submit');
const cancel = byId('cancel');
const save = byId('save');
const progress = byId('progress');
let currentJob = null;
let busy = false;

save.textContent = saveLabel;

function selectedFormat() { return new FormData(form).get('format'); }

function updateFormat() {
  const format = selectedFormat();
  byId('audio-quality').hidden = format !== 'mp3';
  byId('video-quality').hidden = format !== 'mp4';
  if (!currentJob) byId('file-type').textContent = format.toUpperCase();
}

function status(state, title, detail, percent) {
  byId('output-body').dataset.state = state;
  byId('status').textContent = title;
  byId('description').textContent = detail;
  progress.hidden = state !== 'running';
  if (Number.isFinite(percent)) progress.value = percent;
  else progress.removeAttribute('value');
}

function setBusy(value) {
  busy = value;
  submit.disabled = value;
  submit.textContent = value ? 'Converting…' : 'Convert';
}

function showLinkError(message = '') {
  const error = byId('link-error');
  link.setAttribute('aria-invalid', String(Boolean(message)));
  error.textContent = message;
  error.hidden = !message;
}

async function request(path, options = {}) {
  let response;
  let body;
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 12_000);
  try {
    response = await fetch(`${apiBase}${path}`, { ...options, signal: controller.signal });
    body = await response.json().catch(() => null);
  } catch {
    throw new Error('Could not reach the conversion server. Check your connection and try again.');
  } finally { clearTimeout(timeout); }
  if (!response.ok || !body) throw new Error(body?.error || 'The conversion server could not complete the request.');
  return body;
}

const wait = delay => new Promise(resolve => setTimeout(resolve, delay));

async function track(job) {
  let failures = 0;
  while (currentJob === job && !job.stopped) {
    let info;
    try {
      info = await request(`/api/jobs/${job.id}`);
      failures = 0;
    } catch (error) {
      if (++failures >= 3) throw error;
      if (currentJob === job) status('running', 'Reconnecting…', 'Checking the conversion status again shortly.');
      await wait(1500);
      continue;
    }
    if (currentJob !== job || job.stopped) return;
    if (info.state === 'done') {
      job.filename = info.filename;
      status('done', 'File ready', info.filename);
      save.hidden = false;
      return;
    }
    if (info.state === 'failed' || info.state === 'canceled') {
      throw new Error(info.message);
    }
    let detail = Number.isFinite(info.percent) ? `${info.percent}% of this step` : 'You can keep this page open while ClipShift works.';
    if (Number.isFinite(info.downloadSpeed)) {
      const speed = (info.downloadSpeed / (1024 * 1024)).toFixed(2);
      detail = Number.isFinite(info.percent) ? `${detail} · ${speed} MiB/s from YouTube` : `${speed} MiB/s from YouTube`;
    }
    status('running', info.message, detail, info.percent);
    await wait(1000);
  }
}

form.addEventListener('change', updateFormat);
link.addEventListener('input', () => showLinkError());

byId('paste').addEventListener('click', async () => {
  try {
    const text = (await readClipboard()).trim();
    if (text) { link.value = text; showLinkError(); }
    else showLinkError('Copy a YouTube link first.');
  } catch { showLinkError('Paste the link directly into this field.'); }
  link.focus();
});

form.addEventListener('submit', async event => {
  event.preventDefault();
  if (busy) return;
  const url = normalizeYouTubeUrl(link.value);
  if (!url) { showLinkError('Enter a link to a YouTube video or Short.'); link.focus(); return; }
  showLinkError();

  const format = selectedFormat();
  const job = { id: null, stopped: false };
  currentJob = job;
  byId('file-type').textContent = format.toUpperCase();
  save.hidden = true;
  setBusy(true);
  status('running', 'Starting conversion…', 'Connecting to the conversion server.');
  try {
    const options = format === 'mp4' ? { resolution: Number(quality.value) } : { bitrate: Number(bitrate.value) };
    const response = await request('/api/jobs', {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ url, format, ...options }),
    });
    job.id = response.id;
    cancel.hidden = false;
    await track(job);
  } catch (error) {
    if (currentJob === job && !job.stopped) status('error', 'Conversion unavailable', error.message);
  } finally {
    if (currentJob === job) {
      setBusy(false);
      cancel.hidden = true;
    }
  }
});

cancel.addEventListener('click', async () => {
  const job = currentJob;
  if (!job?.id || job.stopped) return;
  cancel.disabled = true;
  try {
    await request(`/api/jobs/${job.id}`, { method: 'DELETE' });
    job.stopped = true;
    cancel.hidden = true;
    status('idle', 'Conversion canceled', 'Paste a link or convert the same video again.');
    setBusy(false);
  } catch (error) {
    if (currentJob === job && busy && !job.filename) status('running', 'Could not cancel', error.message);
  }
  finally { cancel.disabled = false; }
});

save.addEventListener('click', async () => {
  const job = currentJob;
  if (!job?.filename || save.disabled) return;
  save.disabled = true;
  submit.disabled = true;
  try {
    await saveFile(`${apiBase}/api/jobs/${job.id}/file`, job.filename);
  } catch (error) {
    if (currentJob === job) status('error', 'Could not save the file', error.message || 'The file may have expired.');
  } finally {
    save.disabled = false;
    submit.disabled = busy;
  }
});
