#!/bin/sh
# Builds and runs the Record Skills post-processing (windows/src/SkillsOutput.cs) on Linux with mono, e.g. to make a sample folder:
#   windows/tools/skills-cli-linux.sh --selftest
#   windows/tools/skills-cli-linux.sh --process --video in.mp4 [--wav mic.wav] --out out --whisper whisper-cli --model ggml-base.en-q5_1.bin
set -e
root=$(cd "$(dirname "$0")/.." && pwd)   # windows/
exe=$(mktemp -d)/record-skills-cli.exe
mcs -langversion:5 -nologo -out:"$exe" "$root/src/SkillsOutput.cs" "$root/src/SkillsCliMain.cs"
exec mono "$exe" "$@"
