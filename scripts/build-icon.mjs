// Regenerates the Record Skills icon files from the SVG masters in assets/:
//   icon.svg        master artwork, used for 40 px and up
//   icon-small.svg  simplified artwork, used for 16 to 32 px
// and writes icon-1024.png, icon.ico (Windows exe and tray) and icon.icns (macOS) next to them.
//   node scripts/build-icon.mjs [--preview DIR] [--tmp DIR]
// --preview DIR also writes PNG previews and contact sheets on light and dark backgrounds into DIR.
// One dependency, the SVG rasteriser @resvg/resvg-js (pinned below), installed with npm into --tmp DIR
// (default: record-skills-icon in the system temp folder). Nothing is installed into the repo.
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const RESVG = "@resvg/resvg-js@2.6.2";
const SMALL_MAX = 32;
const ICO_SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256];
/** icns chunk type -> pixel size. ic04 / ic05 are RLE ARGB, the rest PNG; ic11..ic14 and ic10 are the @2x entries. */
const ICNS = [
  ["ic04", 16], ["ic05", 32], ["icp6", 64], ["ic07", 128], ["ic08", 256], ["ic09", 512], ["ic10", 1024],
  ["ic11", 32], ["ic12", 64], ["ic13", 256], ["ic14", 512],
];
const PREVIEW_SIZES = [16, 32, 64, 256, 1024];

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const assets = join(root, "assets");
const arg = (name) => {
  const i = process.argv.indexOf(name);
  return i < 0 ? null : resolve(process.argv[i + 1]);
};
const tmp = arg("--tmp") ?? join(tmpdir(), "record-skills-icon");
const preview = arg("--preview");

function loadResvg() {
  mkdirSync(tmp, { recursive: true });
  const req = createRequire(join(tmp, "package.json"));
  try {
    return req("@resvg/resvg-js").Resvg;
  } catch {
    const r = spawnSync(`npm install --prefix "${tmp}" --no-save --no-audit --no-fund ${RESVG}`, { shell: true, encoding: "utf8" });
    if (r.status !== 0) throw new Error(`npm install ${RESVG} failed:\n${r.stdout}${r.stderr}`);
    return req("@resvg/resvg-js").Resvg;
  }
}
const Resvg = loadResvg();
const render = (svg, size) => new Resvg(svg, { fitTo: { mode: "width", value: size } }).render();
const master = readFileSync(join(assets, "icon.svg"), "utf8");
const small = readFileSync(join(assets, "icon-small.svg"), "utf8");
const rendered = new Map();
function icon(size) {
  if (!rendered.has(size)) rendered.set(size, render(size <= SMALL_MAX ? small : master, size));
  return rendered.get(size);
}
const png = (size) => icon(size).asPng();

function ico(sizes) {
  const images = sizes.map(png);
  const dir = Buffer.alloc(6 + 16 * sizes.length);
  dir.writeUInt16LE(1, 2);
  dir.writeUInt16LE(sizes.length, 4);
  let offset = dir.length;
  sizes.forEach((size, i) => {
    const e = 6 + 16 * i;
    dir.writeUInt8(size % 256, e);
    dir.writeUInt8(size % 256, e + 1);
    dir.writeUInt16LE(1, e + 4);
    dir.writeUInt16LE(32, e + 6);
    dir.writeUInt32LE(images[i].length, e + 8);
    dir.writeUInt32LE(offset, e + 12);
    offset += images[i].length;
  });
  return Buffer.concat([dir, ...images]);
}

/** One channel in the icns run-length code: n < 128 copies n + 1 bytes, n >= 128 repeats the next byte n - 125 times. */
function rle(bytes) {
  const out = [];
  let i = 0;
  while (i < bytes.length) {
    let run = 1;
    while (run < 130 && i + run < bytes.length && bytes[i + run] === bytes[i]) run++;
    if (run >= 3) {
      out.push(run + 125, bytes[i]);
      i += run;
      continue;
    }
    const start = i;
    while (i < bytes.length && i - start < 128 && !(i + 2 < bytes.length && bytes[i] === bytes[i + 1] && bytes[i] === bytes[i + 2])) i++;
    out.push(i - start - 1, ...bytes.subarray(start, i));
  }
  return Buffer.from(out);
}
function unrle(buf, count) {
  const out = [];
  let p = 0;
  while (out.length < count) {
    const n = buf[p++];
    if (n < 128) for (let k = 0; k <= n; k++) out.push(buf[p++]);
    else {
      for (let k = 0; k < n - 125; k++) out.push(buf[p]);
      p++;
    }
  }
  return { bytes: out, used: p };
}
/** resvg's premultiplied RGBA as straight-alpha channels in A, R, G, B order. */
function argbChannels(size) {
  const px = icon(size).pixels;
  const ch = [0, 1, 2, 3].map(() => Buffer.alloc(size * size));
  for (let i = 0; i < size * size; i++) {
    const a = px[i * 4 + 3];
    ch[0][i] = a;
    for (let c = 0; c < 3; c++) ch[c + 1][i] = a === 0 ? 0 : Math.min(255, Math.round((px[i * 4 + c] * 255) / a));
  }
  return ch;
}
function icns() {
  const chunks = ICNS.map(([type, size]) => {
    const data = type === "ic04" || type === "ic05" ? Buffer.concat([Buffer.from("ARGB"), ...argbChannels(size).map(rle)]) : png(size);
    const head = Buffer.alloc(8);
    head.write(type, 0, "latin1");
    head.writeUInt32BE(8 + data.length, 4);
    return Buffer.concat([head, data]);
  });
  const head = Buffer.alloc(8);
  head.write("icns", 0, "latin1");
  head.writeUInt32BE(8 + chunks.reduce((n, c) => n + c.length, 0), 4);
  return Buffer.concat([head, ...chunks]);
}

const PNG_MAGIC = "89504e470d0a1a0a";
function pngSize(buf, what) {
  if (buf.toString("hex", 0, 8) !== PNG_MAGIC || buf.toString("latin1", 12, 16) !== "IHDR") throw new Error(`${what}: not a PNG`);
  return buf.readUInt32BE(16);
}
function checkIco(buf) {
  const n = buf.readUInt16LE(4);
  if (buf.readUInt16LE(2) !== 1 || n !== ICO_SIZES.length) throw new Error("icon.ico: bad header");
  return ICO_SIZES.map((size, i) => {
    const e = 6 + 16 * i;
    const data = buf.subarray(buf.readUInt32LE(e + 12), buf.readUInt32LE(e + 12) + buf.readUInt32LE(e + 8));
    if ((buf[e] || 256) !== size || pngSize(data, `icon.ico ${size}`) !== size) throw new Error(`icon.ico: entry ${i} is not a ${size} px PNG`);
    return `${size}`;
  });
}
function checkIcns(buf) {
  if (buf.toString("latin1", 0, 4) !== "icns" || buf.readUInt32BE(4) !== buf.length) throw new Error("icon.icns: bad header");
  const seen = [];
  for (let p = 8; p < buf.length; ) {
    const type = buf.toString("latin1", p, p + 4);
    const len = buf.readUInt32BE(p + 4);
    const data = buf.subarray(p + 8, p + len);
    const want = ICNS.find(([t]) => t === type);
    if (!want) throw new Error(`icon.icns: unexpected chunk ${type}`);
    if (type === "ic04" || type === "ic05") {
      if (data.toString("latin1", 0, 4) !== "ARGB") throw new Error(`icon.icns ${type}: no ARGB header`);
      const expect = argbChannels(want[1]);
      let q = 4;
      for (const channel of expect) {
        const { bytes, used } = unrle(data.subarray(q), channel.length);
        if (!channel.equals(Buffer.from(bytes))) throw new Error(`icon.icns ${type}: channel does not decode back`);
        q += used;
      }
      if (q !== data.length) throw new Error(`icon.icns ${type}: trailing bytes`);
    } else if (pngSize(data, `icon.icns ${type}`) !== want[1]) throw new Error(`icon.icns ${type}: not a ${want[1]} px PNG`);
    seen.push(`${type}=${want[1]}`);
    p += len;
  }
  if (seen.length !== ICNS.length) throw new Error(`icon.icns: ${seen.length} chunks, expected ${ICNS.length}`);
  return seen;
}

const icoBuf = ico(ICO_SIZES);
const icnsBuf = icns();
writeFileSync(join(assets, "icon-1024.png"), png(1024));
writeFileSync(join(assets, "icon.ico"), icoBuf);
writeFileSync(join(assets, "icon.icns"), icnsBuf);
console.log(`icon-1024.png ${png(1024).length} bytes`);
console.log(`icon.ico ${icoBuf.length} bytes: ${checkIco(icoBuf).join(", ")}`);
console.log(`icon.icns ${icnsBuf.length} bytes: ${checkIcns(icnsBuf).join(", ")}`);

/** Every ico size at 1:1 and the small ones enlarged pixel for pixel, on one background. */
function contactSheet(background) {
  const uri = (size) => `data:image/png;base64,${png(size).toString("base64")}`;
  const parts = [];
  let x = 24;
  for (const size of ICO_SIZES) {
    parts.push(`<image x="${x}" y="${24 + 256 - size}" width="${size}" height="${size}" href="${uri(size)}"/>`);
    x += size + 24;
  }
  const width = x;
  x = 24;
  for (const size of [16, 20, 24, 32, 48]) {
    const shown = size * 8;
    parts.push(`<image x="${x}" y="320" width="${shown}" height="${shown}" image-rendering="optimizeSpeed" href="${uri(size)}"/>`);
    x += shown + 24;
  }
  const w = Math.max(width, x);
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="728" viewBox="0 0 ${w} 728"><rect width="${w}" height="728" fill="${background}"/>${parts.join("")}</svg>`;
  return render(svg, w).asPng();
}
if (preview) {
  mkdirSync(preview, { recursive: true });
  for (const size of PREVIEW_SIZES) writeFileSync(join(preview, `icon-${size}.png`), png(size));
  writeFileSync(join(preview, "contact-light.png"), contactSheet("#F3F3F3"));
  writeFileSync(join(preview, "contact-dark.png"), contactSheet("#1F1F1F"));
  console.log(`previews in ${preview}`);
}
