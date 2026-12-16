# Record Skills

Record Skills is a small Windows tray app that records your screen or one window while you talk through a task. Each
recording is saved as a folder in Downloads with the video and a timestamped transcript of what you said, ready to hand to
a person who should learn the task.

Everything happens on your PC. There is no account, no sign-in and no upload.

## Download and install

1. Download and double-click `Record-Skills-Setup-0.1.0.exe`.
2. Record Skills isn't code-signed. If Windows SmartScreen says "Windows protected your PC", click **More info**, then **Run anyway**.
3. Read and accept the MIT licence. Click **Next** through setup, then **Install**. The desktop shortcut is optional.
4. Click **Finish** to launch Record Skills.

Setup works offline and needs no administrator rights. It includes FFmpeg, whisper.cpp and the speech model.

## Uninstall

Go to **Settings > Apps > Installed apps > Record Skills > Uninstall** or use **Control Panel > Programs and Features**.
Uninstalling leaves your recordings in Downloads and keeps your settings and logs in `%LOCALAPPDATA%\Record Skills`.

## Record

1. Open **Record Skills** from the Desktop or Start Menu. The picker opens right away.
2. Pick a screen or an open window. A browser tab is recorded as its browser window. The title is optional, and the **Microphone** switch is on by default.
3. Click **Start recording** (or press Enter), then do the task and say what you are doing as you go.
4. Stop with **Ctrl+Shift+R** or with **Stop** on the small control bar that floats on the recorded screen.

Click **Cancel**, press Esc or close the picker with **X**. Record Skills stays in the tray.
Click the tray icon or press **Ctrl+Shift+R** to reopen the picker.
If you launch the app while it's recording or saving, the picker stays out of the way.

After you stop, the tray shows "Saving..." while the video is compressed and the transcript is written. When it is done
you get a "Saved in Downloads" notice and Explorer opens with the new folder selected.

The tray icon's right-click menu has:

- **Record...**: opens the picker.
- **Microphone** (on by default, the same switch as in the picker) and **Webcam** (off by default): apply to the next recording and are remembered.
- **Open last recording**: opens the newest recording folder in Downloads.
- **Quit**: if a recording is running it is stopped and saved first.

## Where your files go

Each recording is its own folder directly in your Downloads folder, named after the day it started:

```
Downloads\Skill Recorded (11, December)\
  video.mp4        the recording (H.264 + AAC, at most 1280x720 and 50 MB)
  transcript.md    what you said as "[mm:ss] text" lines under a heading with the title, date and duration
  transcript.vtt   the same transcript as WebVTT captions
```

- A second recording on the same day is `Skill Recorded (11, December) 2`, then ` 3`, and so on. An existing folder is
  never reused or overwritten.
- The title is not part of the folder name. It is the heading of `transcript.md`: the title you typed, else the recorded
  window's title, else "Recording".
- When there was no speech, `transcript.md` says so in one line and there is no `transcript.vtt`.
- While a recording is being saved its folder ends in `.partial`. A folder without that ending is complete.
- Nothing else is recorded or written: no screenshots, no keyboard log, no click log.

## Privacy

- The video and the transcript never leave your PC. Speech is transcribed locally by
  [whisper.cpp](https://github.com/ggml-org/whisper.cpp), which is installed with the app.
- No account, no telemetry, no update check. Record Skills does not connect to the internet.
- Sound comes from the microphone only. Sound played by the PC is not recorded.
- Besides your recordings, the app keeps its settings, a log and temporary work files in `%LOCALAPPDATA%\Record Skills`.

## Requirements

- Windows 10 or 11, 64-bit (x64).
- .NET Framework 4.8, which is part of Windows 10 (version 1903 and later) and Windows 11. Nothing else to install.
- A microphone if you want a transcript.

## Limits

- Transcripts are English only.
- One recording at a time, at most 2 hours. Long recordings are compressed harder to stay under 50 MB.
- Only one copy of the app runs per signed-in user.
- If another app already uses Ctrl+Shift+R, the hotkey does not work. The tray icon and the Stop button still do.

## Troubleshooting

- **Antivirus** software may flag an unsigned screen recorder. If it blocks Record Skills, allow
  `%LOCALAPPDATA%\Programs\Record Skills` in your antivirus settings and run setup again.
- **Log file**: `%LOCALAPPDATA%\Record Skills\record-skills.log`. Paste that path into Explorer's address bar. Look here
  first when a recording fails or the hotkey does nothing.
- **A save failed**: the notice gives the reason and the log has the detail. The raw recording is kept in
  `%LOCALAPPDATA%\Record Skills\pending` so it is not lost.
- **Empty transcript**: check that **Microphone** is ticked in the tray menu and that Windows is using the microphone
  you expect.

## Mac

A macOS build (a menu-bar app) lives in [`mac/`](../mac) in this repository.

## Build from source

On Windows 10 or 11 with [Node.js](https://nodejs.org) 20 or later:

```
node windows/build.mjs
```

The build uses the .NET Framework 4.8 compiler and Inno Setup 6. It finds `ISCC.exe` in the standard Inno Setup 6 folders or
on PATH; otherwise set `RECORD_SKILLS_ISCC` to its full path. The first build downloads whisper.cpp, the speech model and the
Gyan FFmpeg 9.0.2 essentials build into `vendor/` at the repository root and checks each against a pinned SHA-256. Later builds
reuse those files. The script runs the self-test and writes the installer and `SHA256SUMS.txt` to `windows/out/`.

For testing without the tray:

- `"Record Skills.exe" --selftest-skills` runs the self-test.
- `"Record Skills.exe" --smoke SECONDS` (1 to 600) records the primary screen without microphone or webcam, saves the
  folder without opening Explorer and exits with 0 on success or 1 on failure. The last log entry on success is `saved <path>`.
- `"Record Skills.exe" --process --video IN.mp4 [--wav IN.wav] --out FOLDER` builds a recording folder from existing files.

The icon is drawn in `assets/icon.svg` (and `icon-small.svg` for 16 to 32 pixels).
`node scripts/build-icon.mjs` regenerates `icon.ico`, `icon.icns` and `icon-1024.png` from them.

## Third-party notices

Record Skills uses these projects. Each stays under its own licence. The full licence texts are in `THIRD_PARTY_NOTICES.md`.

| Component | How it is used | Licence | Source |
| --- | --- | --- | --- |
| whisper.cpp, build b5907 | shipped in `whisper\` | MIT | <https://github.com/ggml-org/whisper.cpp> |
| Whisper speech model `ggml-base.en-q5_1.bin` | shipped in `whisper\` | MIT (OpenAI Whisper model, converted for whisper.cpp) | <https://huggingface.co/ggerganov/whisper.cpp> and <https://github.com/openai/whisper> |
| FFmpeg 9.0.2 "essentials" build by Gyan | shipped in `ffmpeg\` | GPL v3 | <https://github.com/GyanD/codexffmpeg/releases/tag/9.0.2> and <https://ffmpeg.org> |

## Licence

Record Skills is released under the MIT licence. See `LICENSE`.
