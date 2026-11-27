export const apiBase = window.location.origin;
export const saveLabel = 'Download file';

export async function readClipboard() { return navigator.clipboard.readText(); }

export async function saveFile(url, filename) {
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  document.body.append(link);
  link.click();
  link.remove();
}
