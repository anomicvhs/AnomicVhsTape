# AnomicVhsTape v2

A Windows command-line tool for extracting image sequences from videos and GIFs,
uploading them to Roblox, checking moderation, and copying image IDs.

## Build and run

1. Extract the source archive on Windows 10 or 11 (x64).
2. Run `cmd/setup.cmd` to install or reuse the .NET SDK, FFmpeg, FFprobe, yt-dlp and Deno.
3. Run `cmd/publish.cmd` to create the self-contained `AnomicVhsTape.exe`.
4. Launch the executable. It opens native Windows PowerShell with the AnomicVhsTape commands.
5. Create or select a folder under `tapes/`, and place `vhs-tape.mp4` or `vhs-tape.gif` inside it.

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
frames [--count N] [--fps N] [--grid COLUMNS ROWS]
upload [--count N] [--fps N] [--grid [COLUMNS ROWS]] [--batch N] [--timeout SECONDS] [--reupload] [--status]
remove-moderated
status
copy [--tile COLUMN ROW]
probe [PATH]
add-profile
remove-profile USERID [USERID ...]
list-profiles
yt-download URL [--quality best|HEIGHT]
yt-probe URL [--full]
crop-square PATH
resize PATH WIDTH HEIGHT
```

### Frame extraction

- `frames --count 100`: samples 100 frames across the full video.
- `frames --count 100 --fps 10`: first 100 frames at 10 fps (fails if too short).
- `frames --fps 10`: entire video at 10 fps.
- `frames`: entire video at source average FPS.
- `--grid 3 3`: splits each frame into 9 PNG tiles.

### Upload and moderation

```powershell
add-profile
cd "My Tape"
upload --count 100 --fps 10 --status
copy
```

Default batch is 10 concurrent frame uploads per profile; default upload timeout is
180 seconds. Upload reads a fixed snapshot of the profile TXT files, with separate
workers and a shared rate-limit cooldown for the affected API host. Profile changes
on disk take effect only in a subsequent command. Existing image IDs and unfinished
operation ownership are checkpointed in `vhs-tape.json`; unrelated eligible workers
can finish if a profile fails. Unknown submission outcomes are preserved rather
than automatically resubmitted. `Ctrl+C` saves known upload progress.

The existing tape must match one-pass extraction options for resumption. To replace
an extraction deliberately, run `frames` separately. Native v1 metadata (schema 2)
can still be read; older frame states do not have the new extraction-request flags,
so use plain `upload` to resume old frames or explicitly regenerate them.

`status` distinguishes uploaded, not uploaded, approved, moderated and pending IDs.
`copy` works on partial uploads; grid copying uses only positions shared by all
existing tile lists. `remove-moderated` removes confirmed moderated PNGs and
synchronized grid positions, reporting only the number removed plus important
warnings if checks were unavailable. Review status and unavailable results are not
assumed to be rejection. The app does not resubmit moderated material through a
different profile.

### Media tools

`probe` inspects the tape source, or another local file when a path is supplied.
`yt-probe URL` shows a yt-dlp-style MP4-oriented listing with estimated native,
remux or transcode handling. `yt-probe URL --full` passes through `yt-dlp -F`.
`yt-download` selects the requested quality, stages the downloaded media, remuxes
compatible codecs into MP4 and transcodes when needed (odd source dimensions may be padded by one pixel to permit H.264/yuv420p encoding). The staged partial download
is retained if interrupted; final output is only moved into the assets directory
when successful. Download only media that you are authorized to use.

## Verification

The included `tests/smoke.ps1` is an offline Windows smoke test for the published
executable. No Roblox session or external downloads are needed. Live Roblox
responses and the interactive Windows renderer still require testing with your
own environment and authorized account; API error codes and restrictions can vary.
