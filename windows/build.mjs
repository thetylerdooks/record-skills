// Build and self-test Record Skills, then package its offline Windows installer.
//   node windows/build.mjs
// whisper.cpp and the model are third-party downloads pinned by SHA-256, cached in vendor/ at the repository root (git-ignored).
import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import { copyFileSync, createReadStream, existsSync, mkdirSync, readFileSync, rmSync, statSync, writeFileSync } from "node:fs";
import { constants, setPriority } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { inflateRawSync } from "node:zlib";

const win = resolve(dirname(fileURLToPath(import.meta.url))); // windows/
const root = resolve(win, ".."); // repository root
const CSC = join(process.env.SystemRoot, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
const NAME = "Record Skills";
const VERSION = /public const string Version = "(\d+\.\d+\.\d+)";/.exec(
  readFileSync(join(win, "src", "RecordSkills.cs"), "utf8"),
)[1];
const installed = [
  join(process.env["ProgramFiles(x86)"] || "C:\\Program Files (x86)", "Inno Setup 6", "ISCC.exe"),
  join(process.env.ProgramFiles || "C:\\Program Files", "Inno Setup 6", "ISCC.exe"),
  join(process.env.LOCALAPPDATA || "", "Programs", "Inno Setup 6", "ISCC.exe"),
];
const portable = installed.find((p) => existsSync(p)) || "ISCC.exe";
const ISCC = process.env.RECORD_SKILLS_ISCC || (existsSync(portable) ? portable : "ISCC.exe");
const MODEL = "ggml-base.en-q5_1.bin";
/** The exe's icon, and the resource its tray icon is loaded from (scripts/build-record-skills-icon.mjs makes it). */
const ICON = join(root, "assets", "icon.ico");
const VENDOR = [
  {
    file: "whisper-bin-x64.zip",
    url: "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip",
    sha256: "ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b",
  },
  {
    file: MODEL,
    url: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin",
    sha256: "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f",
  },
];
/** What whisper-cli.exe loads, out of the release zip's Release/ folder. */
const WHISPER_FILE = /^Release\/(whisper-cli\.exe|whisper\.dll|ggml\.dll|ggml-base\.dll|ggml-cpu-[a-z0-9]+\.dll)$/;

// The compiler and the selftest inherit this: the build never competes with what the PC is doing.
setPriority(constants.priority.PRIORITY_BELOW_NORMAL);

const sha256 = (buf) => createHash("sha256").update(buf).digest("hex");

function sha256File(path) {
  return new Promise((done, fail) => {
    const h = createHash("sha256");
    createReadStream(path).on("data", (d) => h.update(d)).on("end", () => done(h.digest("hex"))).on("error", fail);
  });
}

/** The pinned file in vendor/: already there, or downloaded. Always hash-checked. */
async function vendored({ file, url, sha256: want }) {
  const cache = join(root, "vendor");
  mkdirSync(cache, { recursive: true });
  const path = join(cache, file);
  if (existsSync(path) && (await sha256File(path)) === want) return path;
  console.log(`${file}: downloading ${url}`);
  const r = await fetch(url);
  if (!r.ok) throw new Error(`${url}: HTTP ${r.status}`);
  const buf = Buffer.from(await r.arrayBuffer());
  if (sha256(buf) !== want) throw new Error(`${url}: SHA-256 is ${sha256(buf)}, pinned ${want}`);
  writeFileSync(path, buf);
  return path;
}

/** The entries of a zip whose names match `want` (stored or deflated; no zip64). */
function unzip(buf, want) {
  let end = buf.length - 22;
  while (end >= 0 && buf.readUInt32LE(end) !== 0x06054b50) end--;
  if (end < 0) throw new Error("not a zip: no end of central directory");
  const out = [];
  let p = buf.readUInt32LE(end + 16);
  for (let i = buf.readUInt16LE(end + 10); i > 0; i--) {
    if (buf.readUInt32LE(p) !== 0x02014b50) throw new Error("zip: bad central directory");
    const method = buf.readUInt16LE(p + 10);
    const size = buf.readUInt32LE(p + 20);
    const nameLen = buf.readUInt16LE(p + 28);
    const local = buf.readUInt32LE(p + 42);
    const name = buf.toString("utf8", p + 46, p + 46 + nameLen);
    p += 46 + nameLen + buf.readUInt16LE(p + 30) + buf.readUInt16LE(p + 32);
    if (!want.test(name)) continue;
    const start = local + 30 + buf.readUInt16LE(local + 26) + buf.readUInt16LE(local + 28);
    const raw = buf.subarray(start, start + size);
    if (method !== 0 && method !== 8) throw new Error(`zip: ${name} uses compression method ${method}`);
    out.push({ name, data: method === 8 ? inflateRawSync(raw) : Buffer.from(raw) });
  }
  return out;
}

// GyanD/codexffmpeg 9.0.2 essentials, extracted from the verified archive
// SHA-256 60F467265B1E312373DBCD92200C2618A74850F98D3D078E94296BB3FA2047BA.
const FFMPEG = {
  "ffmpeg.exe": "3256173f3f8bffd7df12227c68adf68025edb1832273a9530688a7bb1ed8edec",
  LICENSE: "8ceb4b9ee5adedde47b31e975c1d90c73ad27b6b165a1dcd80c7c545eb65b903",
  "README.txt": "0342de6bb39dd421cbec2c00d89ad274b640d75ad3f2cab09ffd647ce2d8f949",
};

async function checkFfmpegPin(dir) {
  for (const [file, hash] of Object.entries(FFMPEG)) {
    if ((await sha256File(join(dir, file))) !== hash) throw new Error("FFmpeg SHA-256 mismatch: " + file);
  }
  if (!readFileSync(join(dir, "README.txt"), "utf8").includes("Version: 9.0.2-essentials_build-www.gyan.dev"))
    throw new Error("Expected GyanD FFmpeg 9.0.2 essentials");
}

function compile(exe) {
  if (!existsSync(CSC)) throw new Error(`csc.exe not found at ${CSC} (Windows with .NET Framework 4.8 required)`);
  const r = spawnSync(
    CSC,
    [
      "-nologo",
      "-target:winexe",
      "-optimize+",
      "-platform:anycpu",
      `-out:${exe}`,
      `-win32manifest:${join(win, "src", "RecordSkills.manifest")}`,
      `-win32icon:${ICON}`,
      `-resource:${ICON},icon.ico`,
      "-main:RecordSkills.App",
      "-define:RECORD_SKILLS",
      "-r:System.dll",
      "-r:System.Drawing.dll",
      "-r:System.Windows.Forms.dll",
      "-r:System.Security.dll",
      join(win, "src", "Recorder.cs"),
      join(win, "src", "RecordSkills.cs"),
      join(win, "src", "SkillsPicker.cs"),
      join(win, "src", "SkillsOutput.cs"),
    ],
    { encoding: "utf8", windowsHide: true },
  );
  if (r.status !== 0) throw new Error(`csc failed:\n${r.stdout}${r.stderr}`);
}

// ffmpeg: the pinned GyanD essentials zip is downloaded into vendor/ and its three files extracted into vendor/ffmpeg/.
const FFMPEG_ZIP = {
  file: "ffmpeg-9.0.2-essentials_build.zip",
  url: "https://github.com/GyanD/codexffmpeg/releases/download/9.0.2/ffmpeg-9.0.2-essentials_build.zip",
  sha256: "60f467265b1e312373dbcd92200c2618a74850f98d3d078e94296bb3fa2047ba",
};
async function ffmpegFiles() {
  const dir = join(root, "vendor", "ffmpeg");
  const have = Object.keys(FFMPEG).every((f) => statSync(join(dir, f), { throwIfNoEntry: false })?.isFile());
  if (have) return dir;
  const zip = await vendored(FFMPEG_ZIP);
  mkdirSync(dir, { recursive: true });
  for (const e of unzip(readFileSync(zip), /^ffmpeg-[^/]+\/(bin\/ffmpeg\.exe|LICENSE|README\.txt)$/)) {
    writeFileSync(join(dir, e.name.split("/").pop()), e.data);
  }
  return dir;
}
const ffmpegSource = await ffmpegFiles();

const [whisperZip, model] = [await vendored(VENDOR[0]), await vendored(VENDOR[1])];
const whisper = unzip(readFileSync(whisperZip), WHISPER_FILE).map((f) => ({ name: f.name.slice("Release/".length), data: f.data }));
for (const need of ["whisper-cli.exe", "whisper.dll", "ggml.dll", "ggml-base.dll"]) {
  if (!whisper.some((f) => f.name === need)) throw new Error(`whisper-bin-x64.zip has no Release/${need}`);
}
if (!whisper.some((f) => f.name.startsWith("ggml-cpu-"))) throw new Error("whisper-bin-x64.zip has no Release/ggml-cpu-*.dll");

const out = join(win, "out");
rmSync(out, { recursive: true, force: true });
mkdirSync(join(out, "whisper"), { recursive: true });
const exe = join(out, `${NAME}.exe`);
compile(exe);
copyFileSync(join(win, "src", "RecordSkills.exe.config"), `${exe}.config`);
const selftest = spawnSync(exe, ["--selftest-skills"], { encoding: "utf8", windowsHide: true });
if (selftest.status !== 0) throw new Error(`--selftest-skills failed (${selftest.status}):\n${selftest.stdout}${selftest.stderr}`);
console.log(selftest.stdout.trim());

for (const f of whisper) writeFileSync(join(out, "whisper", f.name), f.data);
copyFileSync(model, join(out, "whisper", MODEL));
for (const file of ["LICENSE", "THIRD_PARTY_NOTICES.md"]) copyFileSync(join(root, file), join(out, file));
copyFileSync(join(win, "README.md"), join(out, "README.md"));
const ffmpeg = join(out, "ffmpeg");
mkdirSync(ffmpeg);
for (const file of Object.keys(FFMPEG)) copyFileSync(join(ffmpegSource, file), join(ffmpeg, file));
await checkFfmpegPin(ffmpeg);

const script = join(win, "installer", "RecordSkills.iss");
const result = spawnSync(ISCC, ["/Q", "/DAppVer=" + VERSION, script], { stdio: "inherit", windowsHide: true });
if (result.error?.code === "ENOENT")
  throw new Error(`Inno Setup compiler not found (${ISCC}). Set RECORD_SKILLS_ISCC to the full path to ISCC.exe.`);
if (result.error) throw result.error;
if (result.status !== 0) throw new Error("ISCC failed: " + result.status);
await import("./tools/check-names.mjs");

const setup = "Record-Skills-Setup-" + VERSION + ".exe";
const files = [NAME + ".exe", NAME + ".exe.config", "LICENSE", "THIRD_PARTY_NOTICES.md", "README.md",
  ...whisper.map(f => "whisper/" + f.name), "whisper/" + MODEL, ...Object.keys(FFMPEG).map(f => "ffmpeg/" + f), setup];
const sums = [];
for (const file of files) sums.push(await sha256File(join(out, file)) + "  " + file + "\n");
writeFileSync(join(out, "SHA256SUMS.txt"), sums.join(""));
console.log(statSync(join(out, setup)).size + " bytes", sums.at(-1));
