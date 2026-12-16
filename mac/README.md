# Record Skills for macOS

Record Skills saves a screen or window recording and an English transcript in Downloads. Recording and transcription
run locally on your Mac. You need macOS 14 or later. No account or internet connection is required.

## Install and allow recording

1. Unzip `Record Skills.zip` and move **Record Skills.app** to Applications. Open it and look for the record icon in
   the menu bar. The app has no Dock icon.
2. Choose **Start recording…** from the menu. If macOS asks for screen access, open **System Settings → Privacy &
   Security → Screen & System Audio Recording** and turn on **Record Skills**. Choose **Quit Record Skills** and
   reopen the app. If the picker says screen recording is off, **Open System Settings** takes you to the same pane.
3. Allow microphone or camera access when prompted if you want to use them. Allow access to Downloads to save recordings.

The app is not signed with an Apple Developer ID or notarized. If macOS blocks it, check **System Settings → Privacy & Security** for **Open Anyway**.

## Make a recording

Press **Control+Shift+R** or choose **Start recording…** in the menu. Only the menu command asks macOS for screen
access. If another app uses the shortcut, use the menu.

The light picker opens on the screen under the pointer. It selects the main screen first. Screen previews are snapshots.
Below the screens, each window has its app’s icon and name. Choose a browser window to record the tab it shows.

- Select a window to fill **Title (optional)** with its title. Select a screen to clear it. A title you type stays
  in place when you change the selection. Clear the field to resume automatic titles. The limit is 120 characters.
- **Microphone** starts on. The switch and the menu checkmark share one saved setting. **Webcam** starts off.
  Turn it on in the menu to include a camera bubble. The app records microphone audio only.
- Click **Start recording**, press Return or double-click a row. To leave without recording, click **Cancel**, press
  Esc or close the picker.
- To stop, press **Control+Shift+R** again, click **Stop** on the recording controls or choose **Stop recording**
  in the menu. You can record for up to four hours.

Use Up, Down, Page Up, Page Down, Home and End to move through the list. Tab moves from the list to the title,
microphone, Start and Cancel. Shift+Tab goes back. Space toggles the switch or presses a focused button.
Return on Cancel closes the picker.

## Find your files

When saving finishes, Finder selects the new folder in Downloads. **Open last recording** opens the most recently
created recording folder containing a `video.mp4`. If none exists, it opens Downloads.

A recording started on December 11 goes directly into `Skill Recorded (11, December)`. The name uses the local
start date and English month. If a folder, file or unfinished recording has that name, the app tries
`Skill Recorded (11, December) 2`, then ` 3` and so on.

| File | Contents |
| --- | --- |
| `video.mp4` | H.264 video up to 1280 × 720, with AAC when there’s audio. The encoder aims for 50 MB. Long recordings can exceed that size. |
| `transcript.md` | A heading, date, duration and timestamped speech, or a note if no speech was detected. |
| `transcript.vtt` | Captions, included only when speech was detected. |

Your title appears only in the transcript heading. If the field is blank, the heading uses the recorded window’s
title or, if unavailable, **Recording**.

While saving, the folder ends in `.partial`. The app removes that suffix on success. If saving fails, it shows an
alert, removes the unfinished folder and keeps the raw recording in `pending` under **Application Support → Record
Skills** in your Library. That folder also holds `settings.txt` and `record-skills.log`.

**About Record Skills** shows the icon, version and licence credits. Record Skills, whisper.cpp and OpenAI Whisper
use the MIT licence. The ZIP includes `LICENSE` and `THIRD_PARTY_NOTICES.md` beside the app and inside
`Contents/Resources`. **Quit Record Skills** stops any recording and waits for saves to finish.

## For developers

Run these commands from `mac/`. You need macOS 14 or later and Xcode 15 or later (Swift 5.9).

### Build and package

`WHISPER_CLI` is a self-contained whisper.cpp executable (build b5907 or a build of your own that runs on its own),
and `WHISPER_MODEL` is `ggml-base.en-q5_1.bin` from <https://huggingface.co/ggerganov/whisper.cpp>. The script checks
the model's pinned SHA-256. It uses `../assets/icon.icns` by default; set `APP_ICNS` to override it or pass an empty
value to omit the icon. The app is ad-hoc signed unless `SIGN_IDENTITY` names a codesigning identity.

```sh
swift build -c release
.build/release/RecordSkills --selftest-skills
WHISPER_CLI=/path/to/whisper-cli WHISPER_MODEL=/path/to/ggml-base.en-q5_1.bin ./build-app.sh out
BIN="out/Record Skills.app/Contents/MacOS/Record Skills"
"$BIN" --selftest-skills
```

The script signs the helper and the app, verifies the signature and prints SHA-256 hashes for the executable and
`out/Record Skills.zip`. It leaves the app closed.

### Picker shots

```sh
"$BIN" --picker-shot idle.png --fake --state idle --appearance light
"$BIN" --picker-shot mic-off.png --fake --state mic-off --appearance dark
"$BIN" --picker-shot title.png --fake --state window-title
"$BIN" --picker-shot apps.png
```

Each command draws the panel and title bar offscreen at 2x without requesting permissions or using ScreenCaptureKit.
With `--fake`, the picker lists sample screens and windows. Without it, the rows use real displays and running apps.

### Check capture and local processing

```sh
"$BIN" --check-screen
"$BIN" --smoke 10 --out out
"$BIN" --process input.mp4 --audio speech.wav --title "My task" --date "2026-12-11 14:05" --out out
```

- `--check-screen` prints `screen=granted` or `screen=denied`. A Terminal launch may use Terminal's permission.
- `--smoke N` records the main screen for 1-600 seconds without the microphone, webcam or picker. Exit codes are
  0 for success, 1 for failure, 3 for missing screen access and 4 for timeout after N + 120 seconds.
  For an external timeout, run `./smoke-watchdog.sh "out/Record Skills.app" 10 out`.
- `--process` uses the video's audio when you omit `--audio`. The title and local start time are optional.
  Outside the bundle, set `RECORD_SKILLS_WHISPER_CLI` and `RECORD_SKILLS_WHISPER_MODEL` or pass `--whisper` and `--model`.

Both save commands print the finished folder path and leave Finder alone. Omit `--out` to use Downloads.
