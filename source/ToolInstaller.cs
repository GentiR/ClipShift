using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClipShift
{
    internal sealed class ToolInstaller
    {
        private const string YtDlpBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
        private const string DenoBase = "https://github.com/denoland/deno/releases/latest/download/";
        private const string FfmpegZip = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
        private const string DenoZip = "deno-x86_64-pc-windows-msvc.zip";
        private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        private readonly string folder;

        static ToolInstaller()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Client.DefaultRequestHeaders.UserAgent.ParseAdd("ClipShift/1.0");
        }

        internal ToolInstaller(string folder)
        {
            this.folder = folder;
        }

        internal string YtDlp { get { return Path.Combine(folder, "yt-dlp.exe"); } }
        internal string Deno { get { return Path.Combine(folder, "deno.exe"); } }
        internal string FfmpegFolder { get { return folder; } }
        internal string Ffmpeg { get { return Path.Combine(folder, "ffmpeg.exe"); } }
        internal string Ffprobe { get { return Path.Combine(folder, "ffprobe.exe"); } }

        internal async Task EnsureAsync(bool updateYtDlpOnly, IProgress<JobProgress> progress, CancellationToken stop)
        {
            Directory.CreateDirectory(folder);
            if (!updateYtDlpOnly && File.Exists(YtDlp) && File.Exists(Deno) && File.Exists(Ffmpeg) && File.Exists(Ffprobe))
                return;

            progress.Report(new JobProgress(Stage.Setup, "Setting up conversion tools…"));
            using (await LockAsync(stop).ConfigureAwait(false))
            {
                var staging = Path.Combine(folder, ".install-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    if (updateYtDlpOnly || !File.Exists(YtDlp))
                    {
                        var executable = await FetchAsync(YtDlpBase + "yt-dlp.exe", YtDlpBase + "SHA2-256SUMS", "yt-dlp.exe",
                            staging, "yt-dlp", progress, stop).ConfigureAwait(false);
                        Install(executable, YtDlp);
                    }
                    if (updateYtDlpOnly)
                        return;

                    if (!File.Exists(Deno))
                    {
                        var zip = await FetchAsync(DenoBase + DenoZip, DenoBase + DenoZip + ".sha256sum", null,
                            staging, "Deno", progress, stop).ConfigureAwait(false);
                        Install(Unpack(zip, "deno.exe", staging, stop), Deno);
                    }
                    if (!File.Exists(Ffmpeg) || !File.Exists(Ffprobe))
                    {
                        var zip = await FetchAsync(FfmpegZip, FfmpegZip + ".sha256", null,
                            staging, "FFmpeg", progress, stop).ConfigureAwait(false);
                        var ffmpeg = Unpack(zip, "ffmpeg.exe", staging, stop);
                        var ffprobe = Unpack(zip, "ffprobe.exe", staging, stop);
                        Install(ffmpeg, Ffmpeg);
                        Install(ffprobe, Ffprobe);
                    }
                }
                finally
                {
                    Engine.DeleteTempDirectory(staging);
                }
            }
        }

        private async Task<FileStream> LockAsync(CancellationToken stop)
        {
            var path = Path.Combine(folder, ".install.lock");
            for (;;)
            {
                stop.ThrowIfCancellationRequested();
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException error)
                {
                    var code = error.HResult & 0xffff;
                    if (code != 32 && code != 33) throw;
                }
                await Task.Delay(350, stop).ConfigureAwait(false);
            }
        }

        private static async Task<string> FetchAsync(string url, string checksumUrl, string checksumAsset, string staging,
            string label, IProgress<JobProgress> progress, CancellationToken stop)
        {
            var file = Path.Combine(staging, Path.GetFileName(new Uri(url).AbsolutePath));
            var message = "Downloading " + label + "…";
            progress.Report(new JobProgress(Stage.Setup, message));

            try
            {
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(10));
                    using (var checksum = await Client.GetAsync(checksumUrl, deadline.Token).ConfigureAwait(false))
                    {
                        checksum.EnsureSuccessStatusCode();
                        var manifest = await checksum.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (checksumAsset != null)
                            manifest = manifest.Split('\n').FirstOrDefault(line => Regex.IsMatch(line,
                                @"[ \t]+\*?" + Regex.Escape(checksumAsset) + @"\s*\z")) ?? "";
                        var expected = Regex.Match(manifest, @"\b[0-9a-fA-F]{64}\b");
                        if (!expected.Success)
                            throw new JobException("Could not find the SHA-256 checksum for " + label + ".");

                        using (var response = await OpenDownloadAsync(url, checksum.RequestMessage.RequestUri, deadline.Token).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            using (deadline.Token.Register(() => response.Dispose()))
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var destination = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                            {
                                var buffer = new byte[131072];
                                long written = 0;
                                int last = -1;
                                int length;
                                var total = response.Content.Headers.ContentLength.GetValueOrDefault();
                                while ((length = await stream.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false)) > 0)
                                {
                                    await destination.WriteAsync(buffer, 0, length, deadline.Token).ConfigureAwait(false);
                                    written += length;
                                    if (total <= 0) continue;
                                    var percent = (int)Math.Min(100, written * 100.0 / total);
                                    if (last == percent) continue;
                                    progress.Report(new JobProgress(Stage.Setup, message, percent));
                                    last = percent;
                                }
                                if (total > 0 && written != total)
                                    throw new IOException("The download ended before the entire file was received.");
                            }
                        }

                        deadline.Token.ThrowIfCancellationRequested();
                        progress.Report(new JobProgress(Stage.Setup, "Verifying " + label + "…"));
                        using (var sha = SHA256.Create())
                        using (var contents = File.OpenRead(file))
                        {
                            var digest = BitConverter.ToString(sha.ComputeHash(contents)).Replace("-", "");
                            if (!string.Equals(digest, expected.Value, StringComparison.OrdinalIgnoreCase))
                                throw new JobException("Could not verify " + label + ". Try again.");
                        }
                    }
                    deadline.Token.ThrowIfCancellationRequested();
                }
                return file;
            }
            catch (OperationCanceledException)
            {
                stop.ThrowIfCancellationRequested();
                throw new JobException("The " + label + " download timed out. Try again.");
            }
            catch (HttpRequestException error)
            {
                stop.ThrowIfCancellationRequested();
                throw new JobException("Could not download " + label + ". Check your internet connection and try again.", error.Message);
            }
            catch (IOException)
            {
                stop.ThrowIfCancellationRequested();
                throw;
            }
            catch (ObjectDisposedException)
            {
                stop.ThrowIfCancellationRequested();
                throw;
            }
        }

        private static async Task<HttpResponseMessage> OpenDownloadAsync(string url, Uri checksumUri, CancellationToken stop)
        {
            if (url == FfmpegZip)
            {
                var release = Regex.Match(Path.GetFileName(checksumUri.AbsolutePath),
                    @"\A(?<file>ffmpeg-(?<version>[0-9.]+)-essentials_build\.zip)\.sha256\z");
                if (release.Success)
                {
                    var mirror = "https://github.com/GyanD/codexffmpeg/releases/download/" +
                        release.Groups["version"].Value + "/" + release.Groups["file"].Value;
                    try
                    {
                        var response = await Client.GetAsync(mirror, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
                        if (response.IsSuccessStatusCode) return response;
                        response.Dispose();
                    }
                    catch (HttpRequestException) { stop.ThrowIfCancellationRequested(); }
                }
            }
            return await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stop).ConfigureAwait(false);
        }

        private static string Unpack(string zip, string filename, string staging, CancellationToken stop)
        {
            var path = Path.Combine(staging, filename);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.Entries.SingleOrDefault(item => string.Equals(item.Name, filename, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    throw new JobException("The downloaded package does not contain " + filename + ".");
                using (var source = entry.Open())
                using (var output = File.Create(path))
                {
                    var buffer = new byte[131072];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        stop.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, count);
                    }
                }
            }
            return path;
        }

        private static void Install(string staged, string destination)
        {
            if (File.Exists(destination))
                File.Replace(staged, destination, null);
            else
                File.Move(staged, destination);
        }
    }
}
