import { FileTransfer } from '@capacitor/file-transfer';
import { Clipboard } from '@capacitor/clipboard';
import { Directory, Filesystem } from '@capacitor/filesystem';
import { Share } from '@capacitor/share';

export const apiBase = CLIPSHIFT_API_ORIGIN;
export const saveLabel = 'Save or share file';
const folder = 'ClipShift';

export async function readClipboard() {
  const { value, type } = await Clipboard.read();
  return type.startsWith('text/') ? value : '';
}

async function removeOldExports() {
  const { files } = await Filesystem.readdir({ path: folder, directory: Directory.Cache });
  const olderThan = Date.now() - 24 * 60 * 60 * 1000;
  for (const file of files) {
    if (file.type === 'file' && file.mtime < olderThan) {
      await Filesystem.deleteFile({ path: `${folder}/${file.name}`, directory: Directory.Cache });
    }
  }
}

export async function saveFile(url, filename) {
  const name = filename.replace(/[\\/:*?"<>|\u0000-\u001F]/g, '_');
  const path = `${folder}/${name}`;
  await Filesystem.mkdir({ path: folder, directory: Directory.Cache, recursive: true }).catch(() => {});
  await removeOldExports().catch(() => {});
  const { uri } = await Filesystem.getUri({ path, directory: Directory.Cache });

  try { await FileTransfer.downloadFile({ url, path: uri }); }
  catch {
    await Filesystem.deleteFile({ path, directory: Directory.Cache }).catch(() => {});
    throw new Error('Could not download the file to this device. Check your connection or convert the video again.');
  }
  await Share.share({ title: name, files: [uri], dialogTitle: 'Save or share your ClipShift file' });
}
