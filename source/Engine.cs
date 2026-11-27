using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ClipShift
{
    internal enum Stage { Setup, Download, Convert }

    internal sealed class JobProgress
    {
        internal readonly Stage Stage;
        internal readonly int? Percent;
        internal readonly string Message;

        internal JobProgress(Stage stage, string message, int? percent = null)
        {
            Stage = stage;
            Message = message;
            Percent = percent;
        }
    }

    internal sealed class JobException : Exception
    {
        internal readonly string Details;

        internal JobException(string message, string details = null) : base(message)
        {
            Details = details;
        }
    }

    internal sealed class Engine
    {
        internal const int DefaultAudioBitrate = 192;
        private const string ProgressMarker = "CLIPSHIFT_PROGRESS:";
        private const string ConversionMarker = "CLIPSHIFT_CONVERT:";
        private const string FileMarker = "CLIPSHIFT_FILE:";
        private readonly ToolInstaller tools;

        internal Engine(ToolInstaller tools)
        {
            this.tools = tools;
        }

        internal static string NormalizeYouTubeUrl(string value)
        {
            var text = value.Trim();
            if (!text.Contains("://"))
                text = "https://" + text;

            Uri url;
            if (!Uri.TryCreate(text, UriKind.Absolute, out url) ||
                (url.Scheme != "http" && url.Scheme != "https") || !url.IsDefaultPort || url.UserInfo.Length != 0)
                return null;

            var parts = url.AbsolutePath.Trim('/').Split('/');
            string id = null;
            switch (url.Host)
            {
                case "youtu.be":
                case "www.youtu.be":
                    if (parts.Length == 1)
                        id = parts[0];
                    break;
                case "youtube.com":
                case "www.youtube.com":
                case "m.youtube.com":
                case "music.youtube.com":
                case "youtube-nocookie.com":
                case "www.youtube-nocookie.com":
                    if (parts.Length == 1 && parts[0] == "watch")
                        id = System.Web.HttpUtility.ParseQueryString(url.Query).Get("v");
                    else if (parts.Length == 2 && new[] { "shorts", "live", "embed", "v" }.Contains(parts[0]))
                        id = parts[1];
                    break;
            }

            return id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z")
                ? "https://www.youtube.com/watch?v=" + id
                : null;
        }

        internal async Task<string> ConvertAsync(string url, string folder, bool audioOnly, int resolution,
            IProgress<JobProgress> progress, CancellationToken stop, int audioBitrate = DefaultAudioBitrate)
        {
            Directory.CreateDirectory(folder);
            await tools.EnsureAsync(false, progress, stop).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();

            var staging = Path.Combine(folder, ".clipshift-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                progress.Report(new JobProgress(Stage.Download, "Fetching video information…"));
                var source = Download(url, staging, audioOnly, resolution, audioBitrate, progress, stop);
                var ready = audioOnly ? source : ConvertVideo(source, staging, resolution, progress, stop);
                stop.ThrowIfCancellationRequested();
                if (!File.Exists(ready) || new FileInfo(ready).Length == 0)
                    throw new JobException("The converter did not produce a valid file.");

                var name = Path.GetFileNameWithoutExtension(source);
                return SaveUnique(ready, folder, name, audioOnly ? ".mp3" : ".mp4");
            }
            finally
            {
                DeleteTempDirectory(staging);
            }
        }

        private string Download(string url, string staging, bool audioOnly, int resolution, int audioBitrate,
            IProgress<JobProgress> progress, CancellationToken stop)
        {
            var args = new List<string> {
                "--ignore-config", "--no-playlist", "--match-filters", "!is_live & !is_upcoming",
                "--no-simulate", "--encoding", "utf-8", "--color", "never", "--windows-filenames",
                "--no-cache-dir", "--socket-timeout", "20", "--retries", "3", "--fragment-retries", "3",
                "--ffmpeg-location", tools.FfmpegFolder, "--js-runtimes", "deno:" + tools.Deno,
                "--newline", "--progress", "--progress-delta", "0.25",
                "--progress-template", "download:" + ProgressMarker + "%(progress._percent_str)s",
                "--progress-template", "postprocess:" + ConversionMarker + "%(progress.status)s",
                "--print", "after_move:" + FileMarker + "%(filepath)s",
                "--output", "%(title).100B [%(id)s].%(ext)s"
            };

            if (audioOnly)
                args.AddRange(new[] { "--format", "ba/b", "--extract-audio", "--audio-format", "mp3", "--audio-quality",
                    audioBitrate.ToString(CultureInfo.InvariantCulture) + "K" });
            else
            {
                var sort = resolution > 0 ? "res:" + resolution.ToString(CultureInfo.InvariantCulture) : "res";
                args.AddRange(new[] { "--format", "bv*+ba/b/bv*", "--format-sort", sort + ",vcodec:h264,acodec:aac",
                    "--merge-output-format", "mkv" });
            }

            args.AddRange(new[] { "--", url });
            string path = null;
            var output = ProcessRunner.Run(tools.YtDlp, args, staging, stop, line => {
                if (line.StartsWith(FileMarker, StringComparison.Ordinal))
                    path = line.Substring(FileMarker.Length);
                else if (line.StartsWith(ProgressMarker, StringComparison.Ordinal))
                {
                    double percent;
                    var value = line.Substring(ProgressMarker.Length).Trim().TrimEnd('%');
                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent))
                        progress.Report(new JobProgress(Stage.Download, "Downloading…", ClampPercent(percent)));
                }
                else if (line.StartsWith(ConversionMarker, StringComparison.Ordinal))
                    progress.Report(new JobProgress(Stage.Convert, audioOnly ? "Preparing MP3…" : "Combining video and audio…"));
            });

            if (output.ExitCode != 0)
                throw new JobException("Download failed. Check the link or try updating yt-dlp.", output.Diagnostics);
            if (string.IsNullOrWhiteSpace(path))
                throw new JobException("Could not download this video. Check that it is available and any live stream has ended.", output.Diagnostics);

            var resolved = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(staging, path));
            if (!string.Equals(Path.GetDirectoryName(resolved), staging, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(resolved) || (audioOnly && !string.Equals(Path.GetExtension(resolved), ".mp3", StringComparison.OrdinalIgnoreCase)))
                throw new JobException("Could not find the downloaded file.", output.Diagnostics);

            return resolved;
        }

        internal string ConvertVideo(string source, string staging, int resolution,
            IProgress<JobProgress> progress, CancellationToken stop)
        {
            progress.Report(new JobProgress(Stage.Convert, "Preparing MP4…"));
            var probe = ProcessRunner.Run(tools.Ffprobe, new[] {
                "-v", "error", "-show_entries", "stream=codec_name,codec_type,width,height,pix_fmt:format=duration",
                "-of", "json", source
            }, staging, stop);
            if (probe.ExitCode != 0)
                throw new JobException("Could not read the source file.", probe.Diagnostics);

            var media = new JavaScriptSerializer().Deserialize<MediaInfo>(probe.StandardOutput);
            var video = (media.streams ?? new MediaStream[0]).FirstOrDefault(stream => stream.codec_type == "video");
            var audio = (media.streams ?? new MediaStream[0]).FirstOrDefault(stream => stream.codec_type == "audio");
            if (video == null || video.width < 2 || video.height < 2)
                throw new JobException("The source contains no video track that can be saved as MP4.");

            var downscale = resolution > 0 && Math.Min(video.width, video.height) > resolution;
            var adjustDimensions = video.width % 2 != 0 || video.height % 2 != 0;
            var copyVideo = !downscale && !adjustDimensions && video.codec_name == "h264" &&
                (video.pix_fmt == "yuv420p" || video.pix_fmt == "yuvj420p");
            var args = new List<string> {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-progress", "pipe:1", "-y",
                "-i", source, "-map", "0:v:0", "-map", "0:a:0?"
            };
            if (copyVideo)
                args.AddRange(new[] { "-c:v", "copy" });
            else
            {
                args.AddRange(new[] { "-c:v", "libx264", "-preset", "fast", "-crf", "19", "-pix_fmt", "yuv420p" });
                if (downscale)
                {
                    var bound = resolution.ToString(CultureInfo.InvariantCulture);
                    args.AddRange(new[] { "-vf", video.width >= video.height ? "scale=-2:" + bound : "scale=" + bound + ":-2" });
                }
                else if (adjustDimensions)
                    args.AddRange(new[] { "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2" });
            }

            if (audio != null)
                args.AddRange(audio.codec_name == "aac"
                    ? new[] { "-c:a", "copy" }
                    : new[] { "-c:a", "aac", "-b:a", "192k" });
            var ready = Path.Combine(staging, "ready.mp4");
            args.AddRange(new[] { "-movflags", "+faststart", ready });

            double duration = 0;
            if (media.format != null)
                double.TryParse(media.format.duration, NumberStyles.Float, CultureInfo.InvariantCulture, out duration);

            var output = ProcessRunner.Run(tools.Ffmpeg, args, staging, stop, line => {
                const string marker = "out_time_us=";
                long elapsed;
                if (duration > 0 && line.StartsWith(marker, StringComparison.Ordinal) &&
                    long.TryParse(line.Substring(marker.Length), out elapsed))
                    progress.Report(new JobProgress(Stage.Convert, "Preparing MP4…", ClampPercent(elapsed / (duration * 10000))));
            });
            if (output.ExitCode != 0)
                throw new JobException("MP4 conversion failed.", output.Diagnostics);
            return ready;
        }

        private static int ClampPercent(double value)
        {
            return (int)Math.Max(0, Math.Min(100, value));
        }

        private static string SaveUnique(string source, string folder, string name, string extension)
        {
            for (int index = 1; ; index++)
            {
                var label = index == 1 ? name : name + " (" + index + ")";
                var candidate = Path.Combine(folder, label + extension);
                try
                {
                    File.Move(source, candidate);
                    return candidate;
                }
                catch (IOException)
                {
                    if (!File.Exists(candidate) && !Directory.Exists(candidate))
                        throw;
                }
            }
        }

        internal static void DeleteTempDirectory(string path)
        {
            try { Directory.Delete(path, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private sealed class MediaInfo
        {
            public MediaStream[] streams { get; set; }
            public MediaFormat format { get; set; }
        }

        private sealed class MediaStream
        {
            public string codec_name { get; set; }
            public string codec_type { get; set; }
            public string pix_fmt { get; set; }
            public int width { get; set; }
            public int height { get; set; }
        }

        private sealed class MediaFormat
        {
            public string duration { get; set; }
        }
    }

    internal sealed class ProcessResult
    {
        internal int ExitCode;
        internal string StandardOutput;
        internal string Diagnostics;
    }

    internal static class ProcessRunner
    {
        internal static ProcessResult Run(string executable, IEnumerable<string> args, string workingDirectory,
            CancellationToken stop, Action<string> onOutput = null)
        {
            stop.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable, string.Join(" ", args.Select(Quote))) {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            var output = new StringBuilder();
            var diagnostics = new Queue<string>();
            using (var process = new Process { StartInfo = start })
            {
                process.OutputDataReceived += (sender, e) => {
                    if (e.Data == null) return;
                    if (onOutput == null)
                        output.AppendLine(e.Data);
                    else
                        onOutput(e.Data);
                };
                process.ErrorDataReceived += (sender, e) => {
                    if (e.Data == null) return;
                    if (diagnostics.Count == 20) diagnostics.Dequeue();
                    diagnostics.Enqueue(e.Data);
                };
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using (stop.Register(() => Task.Run(() => StopTree(process))))
                    process.WaitForExit();
                stop.ThrowIfCancellationRequested();
                return new ProcessResult { ExitCode = process.ExitCode, StandardOutput = output.ToString(),
                    Diagnostics = string.Join(Environment.NewLine, diagnostics) };
            }
        }

        private static void StopTree(Process process)
        {
            try
            {
                if (process.HasExited) return;
                var taskkill = Path.Combine(Environment.SystemDirectory, "taskkill.exe");
                var args = "/PID " + process.Id.ToString(CultureInfo.InvariantCulture) + " /T /F";
                using (var killer = Process.Start(new ProcessStartInfo(taskkill, args) { UseShellExecute = false, CreateNoWindow = true }))
                    killer.WaitForExit(5000);
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }

        internal static string Quote(string arg)
        {
            // Windows doubles trailing backslashes and backslashes that precede a quote.
            var escaped = Regex.Replace(arg, "(\\\\*)(\"|$)", match => {
                var slashes = match.Groups[1].Value;
                return slashes + slashes + (match.Groups[2].Value == "\"" ? "\\\"" : "");
            });
            return "\"" + escaped + "\"";
        }
    }
}
