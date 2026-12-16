import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const dir = fileURLToPath(new URL("../out/", import.meta.url));
const forbidden = /\bB\x6ft\b|record skills b\x6ft|test 2|\(test\)/i;
const internal = /\b(?:Local\\RecordSkills|RecordSkills|RECORD_SKILLS)\b/g;
const hits = new Set();
function check(source, value) {
  if (forbidden.test(value.replace(internal, " "))) hits.add(source + ": " + value);
}

const exe = "Record Skills.exe";
const bytes = readFileSync(join(dir, exe));
// CLR string data can begin on either byte alignment.
for (const decoded of [bytes.toString("latin1"), bytes.toString("utf16le"), bytes.toString("utf16le", 1)]) {
  for (const value of decoded.match(/[ -~]{3,}/g) ?? []) check(exe, value);
}
const text = [exe + ".config", "README.md"];
for (const file of text) {
  for (const line of readFileSync(join(dir, file), "utf8").split(/\r?\n/)) check(file, line);
}

const installer = "RecordSkills.iss";
for (const line of readFileSync(join(dir, "..", "installer", installer), "utf8").split(/\r?\n/)) check(installer, line);
const files = readdirSync(dir, { recursive: true });
for (const file of files) check("out", file);
if (hits.size) throw new Error("Unexpected Record Skills names:\n" + [...hits].join("\n"));
console.log("Name check passed for exe, " + text.length + " text files and installer files");
