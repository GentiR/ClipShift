# ClipShift

ClipShift converts YouTube video and Shorts links to MP3 or MP4. This repository contains the Windows app, responsive website, and Android and iOS projects.

## Windows desktop

Open `ClipShift.exe` or open `ClipShift.sln` in Visual Studio. Choose **Debug** and **x64**, then press **F5** to run the **ClipShift** startup project. The Visual Studio project uses **.NET Framework 4.8** and the **.NET desktop development** workload. The interface is in `source/MainWindow.xaml`. [Microsoft’s setup guide](https://learn.microsoft.com/en-us/dotnet/framework/install/guide-for-developers)

Paste or drag a YouTube link onto the link field. To use a saved `.url` shortcut, drag it onto the same field or use **Open link file…**. **Change…** opens the destination folder picker. The app writes the file directly to that folder and defaults to **Downloads**.

Choose **MP3** for audio at 128, 192, or 320 kbps, or **MP4** for video resolutions from 144p to 2160p (4K) and the highest available resolution. The default MP3 setting is 192 kbps.

The first conversion installs yt-dlp, Deno, and FFmpeg. The desktop app runs these tools locally and works independently of the website server.

## Website and conversion server

On Windows, double-click `Start-ClipShift-Web.cmd` in the ClipShift folder. Keep its window open while using the website. If you open `web/public/index.html` directly, it shows the link to the running server.

To start the website from a terminal with [Node.js 24](https://nodejs.org/en/download), run this command from the repository root and open `http://127.0.0.1:4173`.

```sh
node server/start.mjs
```

The server reuses the Windows desktop tool cache when it exists. On other hosts it uses `yt-dlp`, `deno`, `ffmpeg`, and `ffprobe` from `PATH`. You can set explicit paths with `CLIPSHIFT_YTDLP`, `CLIPSHIFT_DENO`, `CLIPSHIFT_FFMPEG`, and `CLIPSHIFT_FFPROBE`.

To build and run the service in Docker from the repository root:

```sh
docker build -t clipshift .
docker run --rm -p 127.0.0.1:4173:4173 clipshift
```

For access over the internet, run the image on a container host and point a public HTTPS URL at port `4173`. Serve the website and API from the same origin. Run a single instance because job status and temporary downloads belong to that instance. The Node service binds to loopback by default, while the Docker image listens on the container network.

Website and mobile use the same resolution and bitrate choices as the desktop app. The web server keeps the original video stream when it fits MP4. High-resolution results may use AV1 or VP9, which need a player that supports those codecs.

The server defaults to 2 GiB per output file, 120 minutes per source video, and 30 minutes per conversion job. For a different host, set `CLIPSHIFT_MAX_MIB`, `CLIPSHIFT_MAX_VIDEO_MINUTES`, and `CLIPSHIFT_TIMEOUT_MINUTES` before starting the server. Finished downloads are available for 20 minutes.

## Android and iOS

The `mobile` directory contains both Capacitor native projects and uses the same responsive converter as the website. **Save or share file** downloads the finished MP3 or MP4 to the phone and opens its native share sheet.

Set `CLIPSHIFT_API_URL` to your deployed ClipShift server's HTTPS origin. The app uses this server to perform conversions, so it needs to be reachable from the phone.

### Android

Install Android Studio 2025.2.1 or newer, Android SDK Platform 36 and the SDK Platform-Tools. From PowerShell at the repository root:

```powershell
Set-Location mobile
npm ci
$env:CLIPSHIFT_API_URL = 'https://your-clipshift-host.example'
npm run android
```

Android Studio opens the prepared project. Use its Build menu to produce an APK or App Bundle. [Android Studio downloads](https://developer.android.com/studio)

### iOS

Use a Mac with Node.js, Xcode 26 or newer, and Xcode Command Line Tools. From Terminal at the repository root:

```sh
cd mobile
npm ci
export CLIPSHIFT_API_URL=https://your-clipshift-host.example
npm run ios
```

Xcode opens the prepared project. Set your signing team under **Signing & Capabilities** to install on a device or archive the app. [Capacitor environment setup](https://capacitorjs.com/docs/getting-started/environment-setup)
