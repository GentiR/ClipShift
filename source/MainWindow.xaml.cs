using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace ClipShift
{
    public partial class MainWindow : Window
    {
        private static readonly int[] Resolutions = { 2160, 1440, 1080, 720, 480, 360, 240, 144, 0 };
        private static readonly int[] AudioBitrates = { 128, Engine.DefaultAudioBitrate, 320 };
        private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(178, 173, 196));
        private static readonly Brush ErrorColor = new SolidColorBrush(Color.FromRgb(255, 168, 179));
        private static readonly Brush SuccessColor = new SolidColorBrush(Color.FromRgb(149, 229, 190));
        private readonly ToolInstaller tools;
        private readonly Engine engine;
        private CancellationTokenSource active;
        private bool closeOnFinish;

        public MainWindow()
        {
            InitializeComponent();

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var toolFolder = Path.Combine(local, "ClipShift", "tools");
            var previousToolFolder = Path.Combine(local, "LinkMedia", "tools");
            if (!Directory.Exists(toolFolder) && Directory.Exists(previousToolFolder))
                toolFolder = previousToolFolder;
            tools = new ToolInstaller(toolFolder);
            engine = new Engine(tools);
            FolderBox.Text = DownloadFolder();
            InitializeQualityChoices();

            UrlBox.TextChanged += (sender, args) => UrlHint.Visibility = UrlBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            PasteButton.Click += (sender, args) => Paste();
            OpenLinkButton.Click += (sender, args) => OpenLinkFile();
            LinkDropZone.PreviewDragOver += PreviewLinkDrag;
            LinkDropZone.PreviewDragLeave += (sender, args) => UrlBox.ClearValue(BorderBrushProperty);
            LinkDropZone.PreviewDrop += DropLink;
            BrowseButton.Click += (sender, args) => Browse();
            ConvertButton.Click += async (sender, args) => await ConvertAsync();
            UpdateButton.Click += async (sender, args) => await UpdateAsync();
            CancelButton.Click += (sender, args) => Cancel();
            OpenButton.Click += (sender, args) => OpenFolder();
            Closing += OnWindowClosing;
            ContentRendered += (sender, args) => Keyboard.Focus(UrlBox);
        }

        private void InitializeQualityChoices()
        {
            foreach (var resolution in Resolutions)
                VideoQualityBox.Items.Add(resolution == 0 ? "Highest available" :
                    resolution.ToString(CultureInfo.InvariantCulture) + "p" + (resolution == 2160 ? " (4K)" : ""));
            VideoQualityBox.SelectedIndex = Array.IndexOf(Resolutions, 1080);

            foreach (var bitrate in AudioBitrates)
                AudioQualityBox.Items.Add(bitrate.ToString(CultureInfo.InvariantCulture) + " kbps");
            AudioQualityBox.SelectedIndex = Array.IndexOf(AudioBitrates, Engine.DefaultAudioBitrate);
        }

        private void Paste()
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    UrlBox.Text = Clipboard.GetText().Trim();
                    UrlBox.Focus();
                    UrlBox.CaretIndex = UrlBox.Text.Length;
                }
                else
                    SetStatus("Copy a YouTube link, then click Paste.");
            }
            catch (ExternalException)
            {
                SetStatus("Could not read the clipboard. Try pasting the link with Ctrl+V.", ErrorColor);
            }
        }

        private void OpenLinkFile()
        {
            var picker = new Microsoft.Win32.OpenFileDialog {
                Title = "Open a YouTube link file",
                Filter = "Internet shortcuts (*.url)|*.url",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) == true)
                SetShortcutLink(picker.FileName);
        }

        private void PreviewLinkDrag(object sender, DragEventArgs args)
        {
            var hasShortcut = ShortcutPath(args.Data) != null;
            var hasLink = DraggedLink(args.Data) != null;
            var accepts = active == null && (hasShortcut || hasLink) && (args.AllowedEffects & DragDropEffects.Copy) != 0;
            args.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
            if (accepts)
                UrlBox.BorderBrush = (Brush)FindResource("Accent");
            else
                UrlBox.ClearValue(BorderBrushProperty);
            args.Handled = true;
        }

        private void DropLink(object sender, DragEventArgs args)
        {
            args.Handled = true;
            UrlBox.ClearValue(BorderBrushProperty);
            if (active != null) return;

            var shortcut = ShortcutPath(args.Data);
            if (shortcut != null)
            {
                SetShortcutLink(shortcut);
                return;
            }

            var link = DraggedLink(args.Data);
            if (link != null)
                SetInputLink(link);
            else
                SetStatus("Drop a YouTube link or an Internet shortcut (.url).", ErrorColor);
        }

        internal static string ShortcutPath(IDataObject data)
        {
            if (!data.GetDataPresent(DataFormats.FileDrop)) return null;
            var paths = data.GetData(DataFormats.FileDrop) as string[];
            return paths != null && paths.Length == 1 &&
                string.Equals(Path.GetExtension(paths[0]), ".url", StringComparison.OrdinalIgnoreCase) ? paths[0] : null;
        }

        internal static string DraggedLink(IDataObject data)
        {
            foreach (var format in new[] { DataFormats.UnicodeText, DataFormats.Text, "UniformResourceLocatorW", "UniformResourceLocator" })
            {
                if (!data.GetDataPresent(format)) continue;
                var value = data.GetData(format);
                var text = value as string;
                var stream = value as MemoryStream;
                if (text == null && stream != null && stream.Length <= 16384)
                    text = (format == "UniformResourceLocatorW" ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8).GetString(stream.ToArray());
                if (string.IsNullOrEmpty(text)) continue;
                var link = Engine.NormalizeYouTubeUrl(text.Trim('\0', ' ', '\r', '\n', '\t', '\uFEFF'));
                if (link != null) return link;
            }
            return null;
        }

        internal static string ReadShortcut(string path)
        {
            using (var file = File.OpenRead(path))
            {
                if (file.Length > 16384) return null;
                using (var reader = new StreamReader(file, true))
                {
                    for (var line = reader.ReadLine(); line != null; line = reader.ReadLine())
                    {
                        if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                            return Engine.NormalizeYouTubeUrl(line.Substring(4));
                    }
                }
            }
            return null;
        }

        private void SetShortcutLink(string path)
        {
            try
            {
                var link = ReadShortcut(path);
                if (link == null)
                    SetStatus("The shortcut does not contain a YouTube video link.", ErrorColor);
                else
                    SetInputLink(link);
            }
            catch (IOException error) { ShowFailure("Could not read the shortcut.", error); }
            catch (UnauthorizedAccessException error) { ShowFailure("Could not read the shortcut.", error); }
        }

        private void SetInputLink(string link)
        {
            UrlBox.Text = link;
            UrlBox.Focus();
            UrlBox.CaretIndex = link.Length;
            SetStatus("YouTube link added.");
        }

        private void Browse()
        {
            using (var dialog = new Forms.FolderBrowserDialog { Description = "Choose where to save the file.",
                SelectedPath = FolderBox.Text, ShowNewFolderButton = true })
            {
                if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(this).Handle)) == Forms.DialogResult.OK)
                    FolderBox.Text = dialog.SelectedPath;
            }
        }

        private void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(FolderBox.Text);
                Process.Start(new ProcessStartInfo(FolderBox.Text) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                ShowFailure("Could not open the folder.", error);
            }
        }

        private async Task ConvertAsync()
        {
            if (active != null) return;
            var url = Engine.NormalizeYouTubeUrl(UrlBox.Text);
            if (url == null)
            {
                SetStatus("Paste a link to a YouTube video or Short.", ErrorColor);
                UrlBox.Focus();
                return;
            }

            var folder = Path.GetFullPath(FolderBox.Text);
            var audio = Mp3Button.IsChecked == true;
            var resolution = audio ? 0 : Resolutions[VideoQualityBox.SelectedIndex];
            var bitrate = audio ? AudioBitrates[AudioQualityBox.SelectedIndex] : Engine.DefaultAudioBitrate;
            await RunAsync("Could not download or convert the file.", async (progress, stop) => {
                var result = await Task.Run(() => engine.ConvertAsync(url, folder, audio, resolution, progress, stop, bitrate));
                SetStatus("Saved " + Path.GetFileName(result), SuccessColor);
            });
        }

        private async Task UpdateAsync()
        {
            if (active != null) return;
            await RunAsync("Could not update yt-dlp.", async (progress, stop) => {
                await Task.Run(() => tools.EnsureAsync(true, progress, stop));
                SetStatus("yt-dlp is up to date.", SuccessColor);
            });
        }

        private async Task RunAsync(string errorMessage, Func<IProgress<JobProgress>, CancellationToken, Task> action)
        {
            using (var operation = new CancellationTokenSource())
            {
                active = operation;
                Details.Visibility = Visibility.Collapsed;
                Details.IsExpanded = false;
                LogBox.Clear();
                SetBusy(true);
                SetStatus("Starting…");
                var progress = new Progress<JobProgress>(step => {
                    if (active != operation || operation.IsCancellationRequested) return;
                    JobProgressBar.IsIndeterminate = !step.Percent.HasValue;
                    JobProgressBar.Value = step.Percent.GetValueOrDefault();
                    SetStatus(step.Message + (step.Percent.HasValue ? "  " + step.Percent.Value + "%" : ""));
                });
                try { await action(progress, operation.Token); }
                catch (OperationCanceledException) { SetStatus("Canceled."); }
                catch (Exception error) { ShowFailure(errorMessage, error); }
                finally
                {
                    active = null;
                    SetBusy(false);
                }
            }

            if (closeOnFinish) Close();
        }

        private void SetBusy(bool busy)
        {
            SettingsPanel.IsEnabled = !busy;
            UpdateButton.IsEnabled = !busy;
            ConvertButton.IsEnabled = !busy;
            OpenButton.IsEnabled = !busy;
            CancelButton.IsEnabled = busy;
            CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            JobProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            JobProgressBar.IsIndeterminate = busy;
            JobProgressBar.Value = 0;
        }

        private void SetStatus(string message, Brush color = null)
        {
            StatusText.Text = message;
            StatusText.Foreground = color ?? Muted;
        }

        private void ShowFailure(string message, Exception error)
        {
            var job = error as JobException;
            SetStatus(job == null ? message : job.Message, ErrorColor);
            LogBox.Text = job == null ? error.GetBaseException().Message : job.Details ?? "";
            Details.Visibility = string.IsNullOrWhiteSpace(LogBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Cancel()
        {
            if (active == null || active.IsCancellationRequested) return;
            CancelButton.IsEnabled = false;
            SetStatus("Canceling…");
            active.Cancel();
        }

        private void OnWindowClosing(object sender, CancelEventArgs args)
        {
            if (active == null) return;
            args.Cancel = true;
            closeOnFinish = true;
            Cancel();
        }

        private static string DownloadFolder()
        {
            var folderId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            IntPtr path;
            var result = SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out path);
            try
            {
                if (result == 0 && path != IntPtr.Zero)
                    return Marshal.PtrToStringUni(path);
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }
            finally
            {
                if (path != IntPtr.Zero) Marshal.FreeCoTaskMem(path);
            }
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

        private sealed class DialogOwner : Forms.IWin32Window
        {
            internal DialogOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; private set; }
        }
    }
}
