# ClipShift for Windows

## Open in Visual Studio

1. Extract the entire ZIP into a folder.
2. In Visual Studio, choose **File → Open → Project/Solution** and select `ClipShift.sln`.
3. Press **F5** to run with the debugger or **Ctrl+F5** to run without it. Open `MainWindow.xaml` in Solution Explorer to edit the interface.

The project targets **.NET Framework 4.8**. If Visual Studio asks for missing components, open **Visual Studio Installer → Modify**, then select **.NET desktop development** and the **.NET Framework 4.8 targeting pack**. [Microsoft’s setup guide](https://learn.microsoft.com/en-us/dotnet/framework/install/guide-for-developers)

## Run the included build

Open `ClipShift.exe` from the extracted folder. Paste a YouTube video or Shorts link, pick **MP3** or **MP4**, then click **Convert and save**. Files go to **Downloads** by default. Use **Change…** to select a different folder.

- **MP3** uses 192 kbps.
- **MP4** supports 144p through 2160p (4K) and the highest available resolution. A selected resolution is a maximum. If the source is smaller, ClipShift keeps its available resolution.

The first conversion downloads and verifies yt-dlp, Deno, and FFmpeg. ClipShift stores these tools in `%LOCALAPPDATA%\ClipShift\tools` or reuses the earlier LinkMedia tools folder if present. If YouTube downloads start failing, try **Update yt-dlp**. **Details** shows the output from the tools when an operation fails.

The supplied logo and Windows icon are in `source\Assets`.
