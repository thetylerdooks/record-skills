// Pictures and layout checks of the Record Skills picker, without showing a window (windows/tools/PickerShot.cs).
//   node windows/tools/picker-shots.mjs [DIR]     DIR defaults to ../picker-shots beside the checkout
// Compiles the app's sources with the harness as the entry point into build/ (git-ignored), runs the layout checks at
// 96/120/144/192 DPI (exit code 1 when one fails), then writes the PNGs. Windows only (in-box .NET Framework compiler).
import { spawnSync } from "node:child_process";
import { copyFileSync, existsSync, mkdirSync } from "node:fs";
import { constants, setPriority } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const win = resolve(dirname(fileURLToPath(import.meta.url)), ".."); // windows/
const root = resolve(win, ".."); // repository root
const CSC = join(process.env.SystemRoot, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
const dir = resolve(process.argv[2] ?? join(root, "build", "picker-shots"));

setPriority(constants.priority.PRIORITY_BELOW_NORMAL);
if (!existsSync(CSC)) throw new Error(`csc.exe not found at ${CSC} (Windows with .NET Framework 4.8 required)`);
mkdirSync(join(root, "build"), { recursive: true });
const exe = join(root, "build", "picker-shot.exe");
const csc = spawnSync(
  CSC,
  [
    "-nologo",
    "-target:winexe",
    "-optimize+",
    "-platform:anycpu",
    `-out:${exe}`,
    `-win32manifest:${join(win, "src", "RecordSkills.manifest")}`,
    "-main:RecordSkills.PickerShot",
    "-define:RECORD_SKILLS",
    "-resource:" + join(root, "assets", "icon.ico") + ",icon.ico",
    "-r:System.dll",
    "-r:System.Drawing.dll",
    "-r:System.Windows.Forms.dll",
    "-r:System.Security.dll",
    join(win, "src", "Recorder.cs"),
    join(win, "src", "RecordSkills.cs"),
    join(win, "src", "SkillsPicker.cs"),
    join(win, "src", "SkillsOutput.cs"),
    join(win, "tools", "PickerShot.cs"),
  ],
  { encoding: "utf8", windowsHide: true },
);
if (csc.status !== 0) throw new Error(`csc failed:\n${csc.stdout}${csc.stderr}`);
copyFileSync(join(win, "src", "RecordSkills.exe.config"), `${exe}.config`);

function run(args) {
  const r = spawnSync(exe, args, { encoding: "utf8", windowsHide: true });
  process.stdout.write(r.stdout);
  process.stderr.write(r.stderr);
  if (r.status !== 0) process.exit(r.status ?? 1);
}
run(["--launch"]);
run(["--real-path"]);
run(["--assert"]);
run(["--shots", dir]);
