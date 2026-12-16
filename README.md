# Record Skills

Record Skills records your screen, or one window, together with your microphone while you talk through a task.
When you stop, it saves the recording as its own folder in your Downloads folder:

```
Downloads/Skill Recorded (16, December)/
  video.mp4
  transcript.md
  transcript.vtt
```

`video.mp4` is the video. `transcript.md` and `transcript.vtt` hold a timestamped English transcript of what you said
(`transcript.vtt` only when speech was detected). Everything happens on your computer: there is no account, no sign-in
and no upload.

## Requirements

| | Windows | macOS |
| --- | --- | --- |
| System | Windows 10 or 11, 64-bit | macOS 14 or later |
| To build | Node.js 20 or later, the .NET Framework 4.8 compiler included with Windows, [Inno Setup 6](https://jrsoftware.org/isinfo.php) | Xcode 15 or later (Swift 5.9) |
| Permissions | Microphone access for desktop apps | Screen Recording, plus Microphone (and Camera if you use the webcam) |

## Windows

### Build

```
node windows/build.mjs
```

The build compiles `windows/src` with the C# compiler that ships with Windows, runs the built-in self-test, and
packages `windows/out/Record-Skills-Setup-0.1.0.exe`. The first build downloads whisper.cpp, the speech model and the
FFmpeg build into `vendor/` and checks each download against a pinned SHA-256. Later builds reuse those files.
If Inno Setup is not in a standard location, set `RECORD_SKILLS_ISCC` to the full path of `ISCC.exe`.

`node windows/tools/picker-shots.mjs` draws the picker offscreen and checks its layout at several display scales.

### Install

Double-click `Record-Skills-Setup-0.1.0.exe`. It installs Record Skills for your user only, into
`%LOCALAPPDATA%\Programs\Record Skills`, with Desktop and Start menu shortcuts. It works offline: FFmpeg, whisper.cpp
and the speech model are included.

The installer and the app are **not code-signed**. If Windows SmartScreen says "Windows protected your PC", click
**More info**, then **Run anyway**.

To uninstall, open **Settings > Apps > Installed apps > Record Skills > Uninstall**. Your recordings in Downloads are
kept. Settings and logs in `%LOCALAPPDATA%\Record Skills` are kept too.

See [windows/README.md](windows/README.md) for how to use the app.

## macOS

### Build

```
cd mac
swift build -c release
.build/release/RecordSkills --selftest-skills
WHISPER_CLI=/path/to/whisper-cli WHISPER_MODEL=/path/to/ggml-base.en-q5_1.bin ./build-app.sh out
```

`build-app.sh` puts the app in `out/Record Skills.app` and writes `out/Record Skills.zip`. It needs a self-contained
`whisper-cli` and the model file `ggml-base.en-q5_1.bin`
([download](https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin), SHA-256
`4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f`). The app is ad-hoc signed unless you set
`SIGN_IDENTITY`. See [mac/README.md](mac/README.md).

### Install

Unzip `Record Skills.zip`, move **Record Skills.app** to Applications and open it. Record Skills lives in the menu bar.

The app is **not signed with an Apple Developer ID and not notarized**. If macOS says it cannot be opened, open
**System Settings > Privacy & Security**, find the message about Record Skills, and click **Open Anyway**.
You can also right-click the app in Finder and choose **Open**.

macOS asks for **Screen Recording** permission the first time you start a recording. Turn on Record Skills in
**System Settings > Privacy & Security > Screen & System Audio Recording**, then quit and reopen the app.
Allow the microphone when asked.

## Known limits

- Sound comes from the microphone only. Sound played by the computer is not recorded.
- Transcripts are in English.
- Builds are unsigned, so Windows and macOS show the warnings described above.
- There is no Mac installer (DMG) yet; the Mac app is a zip.

## Licence

Record Skills is MIT licensed; see [LICENSE](LICENSE). Third-party components and their licences are listed in
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md): whisper.cpp (MIT), the Whisper `base.en` speech model (MIT) and,
on Windows, an FFmpeg build (GPL v3).
