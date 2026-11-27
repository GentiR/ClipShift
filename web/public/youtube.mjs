const fullHosts = new Set([
  'youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com',
  'youtube-nocookie.com', 'www.youtube-nocookie.com',
]);

export const resolutions = [144, 240, 360, 480, 720, 1080, 1440, 2160, 0];

export function normalizeYouTubeUrl(value) {
  if (typeof value !== 'string' || value.length > 2048) return null;
  const text = value.trim();
  let url;
  try { url = new URL(text.includes('://') ? text : `https://${text}`); }
  catch { return null; }
  if (!['http:', 'https:'].includes(url.protocol) || url.port || url.username || url.password) return null;

  const parts = url.pathname.split('/').filter(Boolean);
  let id;
  if (['youtu.be', 'www.youtu.be'].includes(url.hostname) && parts.length === 1) {
    [id] = parts;
  } else if (fullHosts.has(url.hostname)) {
    if (parts.length === 1 && parts[0] === 'watch') {
      const ids = url.searchParams.getAll('v');
      if (ids.length === 1) [id] = ids;
    } else if (parts.length === 2 && ['shorts', 'live', 'embed', 'v'].includes(parts[0])) {
      id = parts[1];
    }
  }
  return id && /^[A-Za-z0-9_-]{11}$/.test(id) ? `https://www.youtube.com/watch?v=${id}` : null;
}
