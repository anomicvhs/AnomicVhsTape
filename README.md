# AnomicVhsTape v2.1.0

A Windows command-line tool for extracting image sequences from FFmpeg-compatible
video files and animated images, uploading them to Roblox, checking moderation,
and copying image IDs.

## Release status

v2.1.0 is a pre-release. No automated test suite is included; full end-to-end
validation is pending.

## Build and run

1. Extract the source archive on Windows 10 or 11 (x64).
2. Run `cmd/setup.cmd` to install or reuse the .NET SDK, FFmpeg, FFprobe, yt-dlp and Deno.
3. Run `cmd/publish.cmd` to create the self-contained `AnomicVhsTape.exe`.
4. Launch the executable. It opens native Windows PowerShell with the AnomicVhsTape commands.
5. Create or select a folder under `tapes/` for frame extraction and uploading.
   Media can be located anywhere; pass its relative or absolute file path to
   the command. No fixed source filename or extension is required.

The project targets .NET 8 and retains the original ZstdSharp dependency.
The colored live progress renderer uses the standard .NET console; no new NuGet dependency is needed.

## Accounts

Run `add-profile` and enter your cookie at the masked prompt. The application
retrieves the user ID automatically and stores the cookie as `profiles/USERID.txt`.
Adding the same user replaces the saved cookie. You can manually remove these TXT
files or use `remove-profile USERID [USERID ...]`. `list-profiles` reports live
account information and authentication status; a working cookie does not guarantee
upload permission.

**Keep cookies private.** They are stored in plaintext on disk and must not be
shared or committed. `profiles/` is excluded by `.gitignore`, and `cmd/package.cmd`
packages only an empty profiles directory (not real credentials). The old v1
`ROBLOSECURITY.txt` is no longer used: register your authorized accounts again.
Never paste a cookie into the shell command itself. Only use accounts and assets
that you are authorized to use, and respect Roblox moderation and rate limits.

## Commands

```text
help
frames PATH [--count N] [--fps N] [--grid COLUMNS ROWS]
upload [PATH] [--count N] [--fps N] [--grid [COLUMNS ROWS]] [--batch N] [--timeout SECONDS] [--reupload] [--status]
remove-moderated
status
copy [--tile COLUMN ROW]
probe PATH
add-profile
remove-profile USERID [USERID ...]
list-profiles
yt-download URL [--quality best|HEIGHT] [--path DIRECTORY] [--name NAME]
yt-probe URL [--full]
crop-square PATH
resize PATH WIDTH HEIGHT
```

### Frame extraction

- `frames "video.mp4" --count 100`: samples exactly 100 frames across the full video.
- `frames "video.mp4" --count 100 --fps 10`: extracts up to 100 frames at 10 FPS,
  stopping successfully if the source ends earlier.
- `frames "video.mp4" --fps 10`: extracts the entire video at 10 FPS.
- `frames "video.mp4"`: extracts the entire video at the source average FPS.
- `frames "video.mp4" --count 100 --grid 3 3`: splits each extracted frame into 9 PNG tiles.

For example, a three-second GIF extracted with `--count 100 --fps 10` produces
30 frames, saves them successfully, and allows uploading immediately.

Paths may be relative to the current directory or absolute. Quote paths that
contain spaces. MP4, GIF, AVI, MKV, MOV, WebM and other video formats supported
by the installed FFmpeg build can be used without converting them first.

### Upload and moderation

```powershell
add-profile
cd "My Tape"
upload "video.mp4" --count 100 --fps 10 --status
copy
```

To upload previously extracted frames, run `upload --status` without a media path.
Use `upload --grid --status` for existing grid frames, or provide a path and
`--grid COLUMNS ROWS` to extract and upload a new grid in one pass. A media path
is required for extraction options on `upload`. The `--status` option performs a
moderation check after uploading.

Default batch is 10 concurrent frame uploads per profile; default upload timeout is
180 seconds. Upload reads a fixed snapshot of the profile TXT files, with separate
workers and a shared rate-limit cooldown for the affected API host. Profile changes
on disk take effect only in a subsequent command. Existing image IDs and unfinished
operation ownership are checkpointed in `vhs-tape.json`; unrelated eligible workers
can finish if a profile fails. Unknown submission outcomes are preserved rather
than automatically resubmitted. `Ctrl+C` saves known upload progress.

The existing tape must match one-pass extraction options for resumption, including
the media file identity and extraction settings. To replace an extraction deliberately,
run `frames PATH` separately. Previously saved extractions may use an older source
identity; use plain `upload` (or `upload --grid`) to resume those frames, or explicitly
regenerate them. Legacy tape metadata may require a fresh tape directory.

`status` distinguishes uploaded, not uploaded, approved, moderated and pending IDs.
`copy` works on partial uploads; grid copying uses only positions shared by all
existing tile lists. `remove-moderated` removes confirmed moderated PNGs and
synchronized grid positions, reporting only the number removed plus important
warnings if checks were unavailable. Review status and unavailable results are not
assumed to be rejection. The app does not resubmit moderated material through a
different profile.

### Media tools

`probe PATH` inspects the specified local media file, including its format, duration,
streams, resolution, FPS, and bitrate.

`yt-probe URL` shows a yt-dlp-style MP4-oriented listing with estimated native,
remux or transcode handling. `yt-probe URL --full` passes through `yt-dlp -F`.

### Downloading media

`yt-download` works from any directory and selects the requested quality (best by
default). It saves MP4 output to the current working directory unless an alternate
directory is supplied.

| Option | Description |
| --- | --- |
| `--quality best\|HEIGHT` | Select best quality or a specific video height. |
| `--path DIRECTORY` | Destination directory (absolute or relative); created if missing. |
| `--name NAME` | Custom filename without a directory; appends `.mp4` if needed. |

By default, the filename follows yt-dlp's convention: `Video Title [VideoID].mp4`.

```powershell
yt-download URL
yt-download URL --quality 720
yt-download URL --path "C:\Videos"
yt-download URL --name "My Video"
yt-download URL --quality 1080 --path "C:\Videos" --name "My Video"
```

Replace `URL` with the actual media URL. The downloaded media is staged in the
destination directory, remuxed into MP4 where possible, and transcoded when needed.
Odd source dimensions may be padded by one pixel for H.264/yuv420p encoding.
Partial downloads are retained if interrupted, and completed output is not
overwritten. Download only media that you are authorized to use.
