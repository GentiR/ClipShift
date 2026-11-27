import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { readdir, stat, statfs } from 'node:fs/promises';
import { basename, dirname, extname, join, resolve } from 'node:path';
import { createInterface } from 'node:readline';

const windows = process.platform === 'win32';
const MiB = 1024 * 1024;
const maxMiB = readLimit('CLIPSHIFT_MAX_MIB', 2048, 16384);
const maxMinutes = readLimit('CLIPSHIFT_MAX_VIDEO_MINUTES', 120, 1440);
const timeoutMinutes = readLimit('CLIPSHIFT_TIMEOUT_MINUTES', 30, 120);
const limit = maxMiB * MiB;
const sizeLimitMessage = `The file exceeds ClipShift’s ${maxMiB} MiB limit. Choose a lower resolution.`;
const local = process.env.LOCALAPPDATA;
const cache = windows && local && ['ClipShift', 'LinkMedia']
  .map(name => join(local, name, 'tools')).find(path => existsSync(join(path, 'yt-dlp.exe')));

function tool(name, variable) {
  if (process.env[variable]) return process.env[variable];
  const cached = cache && join(cache, `${name}.exe`);
  return cached && existsSync(cached) ? cached : name;
}

const ytDlp = tool('yt-dlp', 'CLIPSHIFT_YTDLP');
const deno = tool('deno', 'CLIPSHIFT_DENO');
const ffmpeg = tool('ffmpeg', 'CLIPSHIFT_FFMPEG');
const ffprobe = tool('ffprobe', 'CLIPSHIFT_FFPROBE');

function readLimit(name, fallback, maximum) {
  const value = Number(process.env[name] ?? fallback);
  if (!Number.isSafeInteger(value) || value < 1 || value > maximum) {
    throw new Error(`${name} must be a whole number between 1 and ${maximum}.`);
  }
  return value;
}

function updateProgress(job, message, percent = null, downloadSpeed = null) {
  Object.assign(job, { message, percent, downloadSpeed });
}

function progressPercent(value) {
  return Number.isFinite(value) ? Math.round(Math.min(100, Math.max(0, value))) : null;
}

function run(binary, args, cwd, signal, onLine) {
  signal.throwIfAborted();
  return new Promise((resolveProcess, reject) => {
    const child = spawn(binary, args, { cwd, windowsHide: true, detached: !windows, stdio: ['ignore', 'pipe', 'pipe'] });
    const stdout = createInterface({ input: child.stdout });
    let diagnostics = '';
    stdout.on('line', line => onLine?.(line));
    child.stderr.on('data', buffer => { diagnostics = (diagnostics + buffer).slice(-6000); });

    function stop() {
      if (!child.pid || child.exitCode !== null) return;
      if (windows) {
        const killer = spawn('taskkill.exe', ['/pid', String(child.pid), '/t', '/f'], { windowsHide: true, stdio: 'ignore' });
        killer.on('error', () => child.kill());
        killer.on('close', () => { if (child.exitCode === null) child.kill(); });
      } else {
        try { process.kill(-child.pid, 'SIGKILL'); }
        catch (error) { if (error.code !== 'ESRCH') child.kill('SIGKILL'); }
      }
    }

    signal.addEventListener('abort', stop, { once: true });
    child.once('error', error => {
      signal.removeEventListener('abort', stop);
      reject(error);
    });
    child.once('close', code => {
      signal.removeEventListener('abort', stop);
      if (signal.aborted) reject(signal.reason);
      else if (code !== 0) {
        const error = new Error(`Conversion tool exited with status ${code}`);
        error.diagnostics = diagnostics;
        reject(error);
      } else resolveProcess();
    });
  });
}

async function download(job, signal) {
  const { folder, format, resolution, bitrate, url } = job;
  const args = [
    '--ignore-config', '--no-playlist', '--no-simulate', '--no-cache-dir', '--no-plugin-dirs',
    '--windows-filenames', '--encoding', 'utf-8', '--color', 'never', '--socket-timeout', '15',
    '--retries', '2', '--fragment-retries', '2', '--max-filesize', `${maxMiB}M`,
    '--concurrent-fragments', '8', '--match-filters', '!is_live & !is_upcoming',
    '--js-runtimes', deno === 'deno' ? 'deno' : `deno:${deno}`,
    '--newline', '--progress', '--progress-delta', '0.5',
    '--progress-template', 'download:CLIPSHIFT_PROGRESS:%(progress._percent_str)s|%(progress.speed)s',
    '--progress-template', 'postprocess:CLIPSHIFT_POSTPROCESS:%(progress.status)s',
    '--print', 'before_dl:CLIPSHIFT_INPUT:%(duration)s|%(filesize)s',
    '--print', 'after_move:CLIPSHIFT_FILE:%(filepath)j',
    '--no-quiet',
    '--output', '%(title).100B [%(id)s].%(ext)s',
  ];
  if (ffmpeg !== 'ffmpeg') args.push('--ffmpeg-location', ffmpeg);
  if (format === 'mp3') args.push('-f', 'ba/b', '-x', '--audio-format', 'mp3', '--audio-quality', `${bitrate}K`);
  else args.push('-f', 'bv*+ba/b/bv*', '-S', `${resolution ? `res:${resolution}` : 'res'},vcodec:h264,acodec:aac`, '--merge-output-format', 'mp4/mkv');
  args.push('--', url);

  let filepath;
  let mediaFound = false;
  updateProgress(job, 'Fetching video information…');
  await run(ytDlp, args, folder, signal, line => {
    if (line.startsWith('CLIPSHIFT_FILE:')) {
      try { filepath = JSON.parse(line.slice('CLIPSHIFT_FILE:'.length)); } catch { filepath = null; }
    } else if (line.startsWith('CLIPSHIFT_INPUT:')) {
      mediaFound = true;
      const [duration, filesize] = line.slice('CLIPSHIFT_INPUT:'.length).split('|').map(Number);
      if (duration > maxMinutes * 60) {
        job.control.abort(new Error(`This video is longer than ClipShift’s ${maxMinutes}-minute limit.`));
      } else if (filesize > limit) job.control.abort(new Error(sizeLimitMessage));
    } else if (line.startsWith('CLIPSHIFT_PROGRESS:')) {
      const [percent, speed] = line.slice('CLIPSHIFT_PROGRESS:'.length).split('|').map(Number.parseFloat);
      updateProgress(job, 'Downloading from YouTube…', progressPercent(percent), Number.isFinite(speed) && speed > 0 ? speed : null);
    } else if (line.startsWith('CLIPSHIFT_POSTPROCESS:')) {
      updateProgress(job, format === 'mp3' ? 'Preparing MP3…' : 'Combining video and audio…');
    } else if (line.startsWith('[download] File is larger than max-filesize')) {
      job.control.abort(new Error(sizeLimitMessage));
    }
  });

  if (typeof filepath !== 'string') {
    throw new Error(mediaFound ? 'The download did not produce a file. Try a lower resolution or a different video.' :
      'This video could not be downloaded. Check that it is available and any live stream has ended.');
  }
  const source = resolve(folder, filepath);
  if (dirname(source) !== folder) throw new Error('Could not locate the downloaded file.');
  return source;
}

async function makeMp4(source, job, signal) {
  updateProgress(job, 'Checking downloaded video and audio…');
  let details = '';
  await run(ffprobe, [
    '-v', 'error', '-show_entries', 'stream=codec_name,codec_type,width,height,pix_fmt:format=duration', '-of', 'json', source,
  ], job.folder, signal, line => { details += line; });
  const media = JSON.parse(details);
  const streams = media.streams ?? [];
  const video = streams.find(stream => stream.codec_type === 'video');
  const audio = streams.find(stream => stream.codec_type === 'audio');
  if (!video || !video.width || !video.height) throw new Error('The source contains no usable video track.');

  const { width, height } = video;
  const downscale = job.resolution > 0 && Math.min(width, height) > job.resolution;
  const copyVideo = !downscale && (['vp9', 'av1', 'hevc'].includes(video.codec_name) ||
    (video.codec_name === 'h264' && ['yuv420p', 'yuvj420p'].includes(video.pix_fmt)));
  const copyAudio = !audio || audio.codec_name === 'aac';
  if (copyVideo && copyAudio && extname(source).toLowerCase() === '.mp4') return source;

  const filepath = join(job.folder, 'converted.mp4');
  const args = ['-hide_banner', '-loglevel', 'error', '-nostdin', '-nostats', '-progress', 'pipe:1',
    '-y', '-i', source, '-map', '0:v:0', '-map', '0:a:0?'];
  if (copyVideo) args.push('-c:v', 'copy');
  else args.push('-c:v', 'libx264', '-preset', 'veryfast', '-crf', '19', '-pix_fmt', 'yuv420p');
  if (downscale) args.push('-vf', width >= height ? `scale=-2:${job.resolution}` : `scale=${job.resolution}:-2`);
  else if (!copyVideo && (width % 2 !== 0 || height % 2 !== 0)) args.push('-vf', 'scale=trunc(iw/2)*2:trunc(ih/2)*2');
  if (audio) args.push(...(copyAudio ? ['-c:a', 'copy'] : ['-c:a', 'aac', '-b:a', '192k']));
  args.push(filepath);
  const message = copyVideo ? 'Saving original video to MP4…' : 'Re-encoding video for MP4…';
  updateProgress(job, message);
  const duration = Number(media.format?.duration);
  await run(ffmpeg, args, job.folder, signal, line => {
    if (!(duration > 0) || !line.startsWith('out_time_us=')) return;
    job.percent = progressPercent(Number(line.slice('out_time_us='.length)) / (duration * 10000));
  });
  return filepath;
}

export async function convert(job) {
  const control = job.control;
  const deadline = setTimeout(() => control.abort(new Error(`The job exceeded ${timeoutMinutes} minutes. Try a smaller file.`)), timeoutMinutes * 60 * 1000);
  let checking = false;
  const watchSize = setInterval(async () => {
    if (checking) return;
    checking = true;
    try {
      const entries = await readdir(job.folder, { withFileTypes: true });
      let bytes = 0;
      for (const entry of entries) {
        if (entry.isFile()) bytes += (await stat(join(job.folder, entry.name)).catch(() => null))?.size ?? 0;
      }
      if (bytes > 3 * limit) control.abort(new Error(sizeLimitMessage));
      const disk = await statfs(job.folder);
      if (disk.bavail * disk.bsize < 128 * MiB) {
        control.abort(new Error('The ClipShift server is running out of disk space. Free up space and try again.'));
      }
    } catch (error) {
      if (error.code !== 'ENOENT') control.abort(new Error('Could not monitor the temporary conversion files.'));
    } finally { checking = false; }
  }, 1000);

  try {
    const source = await download(job, control.signal);
    const file = job.format === 'mp3' ? source : await makeMp4(source, job, control.signal);
    control.signal.throwIfAborted();
    const info = await stat(file);
    if (info.size === 0) throw new Error('The converter created an empty file. Try another video.');
    if (info.size > limit) throw new Error(sizeLimitMessage);
    return { file, filename: `${basename(source, extname(source))}.${job.format}`, size: info.size };
  } finally {
    clearTimeout(deadline);
    clearInterval(watchSize);
  }
}
