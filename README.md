# AnomicVhsTape

A Windows command-line tool for converting videos and GIFs into frames, uploading them to Roblox and exporting their image IDs.

## Installation

There are two ways to obtain the application on Windows 10 or 11 (x64):

**Prebuilt release:** Download the ready-to-use ZIP from the Releases section, extract it and launch `AnomicVhsTape.exe` without having to build the application locally.

**Build locally:** If you prefer not to rely on a precompiled executable, you can inspect the source code and build the application yourself. Download and extract the source code, then follow these steps.

1. Double-click `cmd/setup.cmd`. It checks for compatible installations of .NET SDK, FFmpeg, FFprobe, yt-dlp and Deno. Existing compatible dependencies are reused, while missing or incompatible ones are downloaded and cryptographically verified. Download versions and optional checksums can be configured in `dependencies.json`.
2. Double-click `cmd/publish.cmd`. It compiles the source code using the .NET SDK available on PATH and creates a standalone `AnomicVhsTape.exe` in the project directory.
3. Launch the executable.

Both CMD files open a console showing progress, results and any errors. Press a key when prompted to close the console. If publishing cannot locate the SDK, ensure that the directory containing `dotnet.exe` is on PATH.

## How to use

1. Open the `tapes` folder in File Explorer and create a separate folder for each tape (for example, `My Tape`).
2. Place an MP4 video or GIF inside that folder. It must be named `vhs-tape.mp4` or `vhs-tape.gif`, respectively. Convert other video formats to MP4 before generating frames.
3. Launch `AnomicVhsTape.exe` and select your tape by entering:

   ```powershell
   cd "My Tape"
   ```

   The `cd` command changes the current working directory. Use `cd ..` to return to the parent folder and select another tape. Commands operate on the selected tape directory.

4. To upload frames, place your own Roblox session cookie in `ROBLOSECURITY.txt` next to the executable. Using a separate Roblox account (burner account) is recommended. Your cookie grants access to the account, so never share it with anyone.

Enter `help` at any time to see the available commands and their options.

| Command | Description |
| --- | --- |
| `help` | Display the available commands and options. |
| `frames` | Convert the source into frames by count or FPS; optionally split frames into a grid. |
| `upload` | Upload generated frames to Roblox. Supports batch sizes and reuploading. |
| `status` | Check the moderation status of uploaded frames. |
| `remove-moderated` | Remove moderated frames from the exported results. |
| `copy` | Copy exported image IDs to the clipboard. |
| `yt-download` | Download a YouTube video into the tape's assets folder. |
| `yt-probe` | Inspect available video formats and quality. |
| `crop-square` | Crop a video into a square. |
| `resize` | Resize a video to the specified width and height. |

Example workflow inside a selected tape:

```powershell
frames --count 100
upload --batch 25
status
copy
```
