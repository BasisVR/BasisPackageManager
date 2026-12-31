#!/usr/bin/env bash
# Compare a committed BPM revision with the upstream pinned by the fixture.
set -euo pipefail

options=()
while [[ ${1:-} == --preset || ${1:-} == --golden || ${1:-} == --write-golden ]]; do
    options+=("$1" "${2:?Expected a file path after $1}")
    shift 2
done
if (( $# > 2 )) || [[ ${1:-} == --help ]]; then
    echo "Usage: $0 [--preset FILE] [--golden FILE | --write-golden FILE] [candidate-ref [new-report-directory]]"
    if [[ ${1:-} == --help ]]; then exit 0; fi
    exit 2
fi

tools=$(cd "$(dirname "$0")" && pwd)
repo=$(git -C "$tools" rev-parse --show-toplevel)
candidate=$(git -C "$repo" rev-parse --verify --end-of-options "${1:-HEAD}^{commit}")
out=${2:-basisvr-results-${candidate:0:12}}
if [[ -e $out || -L $out ]]; then
    echo "Choose a new report directory. Already exists: $out" >&2
    exit 1
fi
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/fixturetest"
cp "$tools"/{basisvr-*.py,test_basisvr_differential.py,basisvr-*.json} "$scratch/fixturetest/"
reference=$(python3 - "$scratch/fixturetest/basisvr-differential.example.json" "$candidate" <<'PY'
import json
from pathlib import Path
import sys

config = Path(sys.argv[1])
settings = json.loads(config.read_text())
settings["candidate_commit"] = sys.argv[2]
config.write_text(json.dumps(settings))
print(settings["reference_commit"])
PY
)

echo "Reference $reference"
echo "Candidate $candidate"
python3 "$scratch/fixturetest/test_basisvr_differential.py"

publish() {
    local revision=$1 target=$2
    mkdir "$target"
    git -C "$repo" archive "$revision" Directory.Build.props src/BasisPM.Core src/BasisPM.Cli |
        tar -x -C "$target"
    dotnet publish "$target/src/BasisPM.Cli" -c Release -o "$target/build" \
        -p:SourceRevisionId="$revision" -p:UseSharedCompilation=false
}

publish "$reference" "$scratch/reference"
publish "$candidate" "$scratch/candidate"
export UPSTREAM_BASISPM="$scratch/reference/build/basispm.dll"
export MULTI_ENGINE_BASISPM="$scratch/candidate/build/basispm.dll"
python3 "$scratch/fixturetest/basisvr-fixture.py" --out "$out" "${options[@]}"
echo "Reports saved in $out"
