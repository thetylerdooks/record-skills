# Record Skills: the picker window

The one window of Record Skills, on Windows and on the Mac. Windows implements it in `recorder/SkillsPicker.cs`; the Mac
app implements the same layout, sizes, colours, texts and keys. All sizes are DIPs (Windows: pixels at 96 DPI; Mac: points).

## Overview

One small, fixed-size window answers three questions and starts: what to record (a screen or a window), an optional
title, microphone on or off. Top to bottom: wordmark and hint, the list of choices, the title field, the microphone
switch, the Start button, a footer with the stop shortcut and Cancel. There is no settings page, no webcam control
(webcam stays in the tray / menu-bar menu) and no second step.

- Opens from the tray / menu-bar icon, its "Record..." item, or the hotkey while idle. Modeless, always on top, on the
  screen the pointer is on, centred in that screen's working area.
- Standard OS title bar with the app icon and the title "Record Skills"; not resizable, no minimise / maximise.
- Light theme only.

## Layout

Client area 520 wide. Height is the content's: at most 660, and never more than 80 % of the working area's height
(window frame included); a shorter list makes a shorter window, so there is no empty area. Side padding 24.

| Element | x | y | Size | Notes |
| --- | --- | --- | --- | --- |
| Logo | 24 | 22 | 26 x 26 | Ink disc, Tally Red dot 11 across in its centre |
| Wordmark "Record Skills" | 60 | 20 | 436 x 30 | Semibold 20, Ink |
| Hint "Pick what to record, then press Start." | 24 | 56 | 472 x 20 | Regular 13, Graphite |
| Choice list | 24 | 90 | 472 (+16 gutter) x L | L = min(rows' height, what is left), at least 120 |
| Label "Title (optional)" | 24 | list + 16 | 472 x 20 | Semibold 13, Ink |
| Title field | 24 | + 6 | 472 x 40 | |
| Microphone row | 24 | + 12 | 472 x 32 | label left, switch right |
| Start button | 24 | + 14 | 472 x 48 | |
| Footer | 24 | + 10 | 28 high | stop hint left, Cancel right |
| Bottom padding | | | 16 | |

Everything under the list is 242 high, everything above it 90, so the list gets at most 328 of a 660 window.

Inside the list: a section label is 26 high (its text sits in the top 22); 14 above a label that is not the first row;
no gap between a label and its first row; 6 between rows. The 16 gutter right of the rows holds the scrollbar thumb.

## Colours

| Name | Value | Used for |
| --- | --- | --- |
| Paper | `#F5F3EE` | window and list background |
| Card | `#FFFFFF` | rows, title field, switch knob |
| Line | `#E2DED5` | row border, disabled Start fill |
| Line strong | `#C4BFB3` | hover border, radio ring, field border, switch track when off, scrollbar thumb |
| Ink | `#111318` | text, logo disc, keyboard focus ring |
| Graphite | `#5B606B` | muted text, section labels, glyphs, scrollbar thumb while dragged |
| Faded | `#A3A8B3` | disabled Start label |
| Teal | `#1FA89A` | selection outline and radio, switch track when on, focused field border |
| Teal tint | `#E9F6F5` | selected row fill (Card with 10 % Teal) |
| Hover | `#FBFAF7` | hovered row fill |
| Tally Red | `#F2463A` | Start button, logo dot; hover `#DC4137`, pressed `#C03B32` |

Paper, Ink, Graphite, Teal and Tally Red are the palette's colours.
Teal marks what is selected or on, and Tally Red is the one primary action.

## Fonts

Windows: Segoe UI (regular) and Segoe UI Semibold. Mac: the system font, regular and semibold. Sizes in DIPs:

| Style | Size | Used for |
| --- | --- | --- |
| Title | Semibold 20 | wordmark |
| Button | Semibold 15 | Start label |
| Strong | Semibold 13 | row names, "Title (optional)", "Microphone" |
| Base | Regular 13 | hint, title text and its cue, Cancel |
| Small strong | Semibold 12 | section labels, "Main" pill |
| Small | Regular 12 | row second lines, footer hint |

Every text is one line. Text that does not fit ends in an ellipsis; nothing wraps and nothing scrolls sideways.

## Rows and cards

Order: section "Screens" with every screen, then section "Windows" with the open windows (the app's own windows are
left out). With nothing to list, the one line "No screens or windows were found." stands in the list.

Every row is a card: Card fill, 1 Line border, corner radius 12, a radio dot 18 across at the right, 16 from the edge.
Text ends 12 before the radio dot.

- **Screen card**, 72 high. Thumbnail box 96 x 54 at 10 from the left, 9 from the top: a picture of what the screen
  shows, taken once when the window opens, fitted inside the box with its own aspect ratio, centred, corner radius 6,
  1 Line-strong border. If the screen cannot be read: the box in Paper with a 1 Line border and a Graphite monitor
  glyph (34 x 22 outline, 2 thick, with a stand). Text starts 14 right of the box: the screen's name (its model name,
  else "Screen N"), Strong, in a 20-high line; under it "5120 x 2160" (pixels, " x " between), Small, Graphite, in an
  18-high line; the two lines are centred vertically. The main screen has a "Main" pill 8 right of its name: 20 high,
  as wide as its text plus 16, fully rounded, fill = the row's fill with 16 % Teal, text `#196560` (Teal with 45 % Ink).
  A long name is cut so the pill always fits.
- **Window row**, 48 high. The app's real icon, 32 x 32, 12 from the left, centred vertically (the Record Skills icon
  when the app's icon cannot be read). Text starts 12 right of the icon: the app's name, Strong, 20-high line; the
  window title under it, Small, Graphite, 18-high line; both centred vertically. A window without a title shows only
  the app's name, centred vertically.
- **Scrolling**: vertical only. Mouse wheel / trackpad (54 per wheel notch). When the rows are taller than the list, a
  thumb appears in the gutter: 4 wide, 7 right of the rows, fully rounded, at least 28 high, Line strong; it can be
  dragged (Graphite while dragged), and a click above or below it jumps there. No track, no arrows. Where rows continue
  past the top or bottom edge they fade into Paper over 20.

The first selection is the main screen (else the first screen, else the first window).

## Title field

Label "Title (optional)" above a 472 x 40 field: Card fill, corner radius 10, 1 Line-strong border, text inset 14,
Base font, Ink. While empty it shows the cue "Goes in the transcript heading" in the platform's placeholder grey. At
most 120 characters.

Choosing a window fills the field with that window's title; choosing a screen empties it. Once the user has typed
something, choices no longer change it (clearing the field by hand turns the filling back on).

The title heads `transcript.md` and nothing else. It is not part of any file or folder name, so the window never says
"name" or "file name".

## Mic switch

A 472 x 32 row: "Microphone" (Strong) at the left, the switch at the right. Track 40 x 22, fully rounded: Teal when
on, Line strong when off. Knob 16 across, Card, 3 from the track's edge, at the right when on. The whole row is the
click target. It is the same setting as "Microphone" in the tray / menu-bar menu: flipping either saves the setting
and the other shows it. Default on.

## Start button

"Start recording", 472 x 48, corner radius 12, Tally Red, label white Semibold 15, centred. The app draws the button
itself. Under it, in the footer: "Ctrl+Shift+R stops the recording" (Small, Graphite; the Mac shows its own shortcut)
at the left and the quiet button "Cancel" at the right: Base, Graphite, no fill, 28 high, as wide as its text plus 8
on each side, placed so the text ends at the content's right edge.

## States

| State | Look |
| --- | --- |
| Idle | main screen selected, title empty with its cue, microphone as saved, Start enabled |
| Row hover | fill Hover, border 1 Line strong |
| Row selected | fill Teal tint, border 2 Teal, radio = Teal disc with a white dot 7 across |
| Row not selected | radio = Card disc with a 1.5 Line-strong ring |
| Window selected with title | as selected; the title field holds the window's title (start of the text when it is longer) |
| Title field focused | border 2 Teal |
| Mic off | track Line strong, knob at the left |
| Start hover / pressed | fill `#DC4137` / `#C03B32` |
| Start disabled | nothing to select: fill Line, label Faded; Enter and double-click do nothing |
| Cancel hover / pressed | text Ink on a rounded (8) fill `#EAE6DF` / Line |
| Keyboard focus | only after keyboard use: Start gets a 2 Ink outline with a 1 white line inside it, the switch a 1 Ink ring 2 outside its track, Cancel a 1 Ink outline; in the list the selected row is the focus |

## Keys

- Enter: Start, from anywhere including the title field (on Cancel it cancels).
- Esc and closing the window both cancel. On Windows, Record Skills stays in the tray.
- Double-click on a row: Start with that row.
- In the list: Up / Down move the selection, Page Up / Page Down by a page, Home / End to the first / last choice; the
  selection is kept in view, and the first choice of a section brings its label into view.
- Space: flips the switch, presses the focused button.
- Tab order: list, title, microphone, Start, Cancel. The list has the focus when the window opens.
- Accessibility names and roles: list "What to record" (list; its description is the selected choice), text field
  "Title (optional)", "Microphone" (check button, description On / Off), "Start recording" and "Cancel" (buttons).

## DPI rules

- One scale for the whole window: `s = dpi / 96` of the screen the window is on. Every size in this document is
  multiplied by `s` and rounded once. Fonts are created at `size x s` pixels. Lines of 1 are never thinner than one pixel.
- Windows: no WinForms autoscaling (`AutoScaleMode.None`, no `AutoScaleDimensions`, no form `Font`). The DPI comes from
  the monitor under the pointer before the window exists and from the window (`GetDpiForWindow`) once it does; on
  `WM_DPICHANGED` the same code rebuilds fonts and positions for the new DPI and moves the window to the suggested
  place. Thumbnails (192 x 108 at most) and icons (64) are made once, large enough for 200 %, and drawn scaled.
- Mac: points are DIPs; AppKit does the scaling.
- `node scripts/picker-shots.mjs` draws the window without showing it at 96 / 120 / 192 DPI and checks the layout at
  96 / 120 / 144 / 192 DPI: everything inside the client area, nothing overlapping, the title box visible, the Start
  label drawn in white on the button, no native scrollbars, no row text outside its row.

Why autoscaling is banned: the first picker set the form's `Font` and used `AutoScaleMode.Dpi`. Each label added to
the form then reacted to the parent's font change by resuming the form's layout, which scaled the children by
`dpi / 96` right there; the form's own `ResumeLayout` scaled their sizes a second time. At 125 % the list grew
over the title box and the footer label grew over the Start button, hiding its text. At 100 % the factor is 1 and
nothing showed.

## Output

- No parent folder. Each recording is its own folder directly in Downloads (the Downloads known folder, wherever the
  user moved it), named `Skill Recorded (D, Month)` after the day the recording started, local time: the day without a
  leading zero and the English month name whatever the system language, e.g. `Skill Recorded (11, December)`.
- When that name is taken, a space and a number are added: `Skill Recorded (11, December) 2`, then ` 3`, and so on. A
  name that exists (as a folder, a file or a `.partial`) is never reused or written into.
- The title is only in the header of `transcript.md` (what was typed, else the recorded window's title, else
  `Recording`); it is never part of the folder's name.
- The folder holds only `video.mp4`, `transcript.md` and `transcript.vtt`; the `.vtt` exists only when there is speech.
- The folder is built as `<name>.partial` and renamed when complete; a failed save removes its `.partial`.
- The tray / menu-bar menu has "Open last recording": the newest `Skill Recorded (...)` folder in Downloads that holds
  a `video.mp4`, else Downloads.

The Mac port must implement the same rule in `SkillsOutput.swift` and its selftests.

## Naming

- The product is "Record Skills" everywhere a user sees it: window and tray titles, notifications, installer, shortcut.
- Exe / app: `Record Skills.exe` / `Record Skills.app`.
- Windows install folder: `%LOCALAPPDATA%\Programs\Record Skills`.
- Windows data and log: `%LOCALAPPDATA%\Record Skills\`, log `record-skills.log`.
- Windows installer: `Record-Skills-Setup-0.1.0.exe`.
- Internal identifiers (source file names, class names, the build script, the mutex) may keep `RecordSkills`.
