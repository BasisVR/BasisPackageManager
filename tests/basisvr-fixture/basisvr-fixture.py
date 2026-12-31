#!/usr/bin/env python3
"""Run the BasisVR comparison against a tiny local Git repository."""
import argparse
import json
import os
import re
from pathlib import Path
import socketserver
import subprocess
import sys
import tempfile
import threading

TOOLS = Path(__file__).resolve().parent


def read_preset(path):
    preset = json.loads(path.read_text())
    if not preset.get("id") or not preset.get("packages"):
        raise ValueError("Expected a preset id and a nonempty packages list")
    seen = {"com.extra", "com.basis.framework", "com.basis.sdk"}
    for entry in preset["packages"]:
        name = entry["id"]
        if not re.fullmatch(r"[a-z0-9]+(?:[.][a-z0-9_-]+)+", name) or name in seen:
            raise ValueError(f"Invalid, duplicate or reserved fixture package: {name}")
        if entry.get("version") != "checkout:Basis":
            raise ValueError("Fixture presets require checkout:Basis packages")
        seen.add(name)
    return preset


def create_source(source, preset=None):
    source.mkdir()
    env = dict(os.environ, GIT_AUTHOR_DATE="2024-01-01T00:00:00Z",
               GIT_COMMITTER_DATE="2024-01-01T00:00:00Z", GIT_CONFIG_GLOBAL=os.devnull,
               GIT_AUTHOR_NAME="Fixture", GIT_COMMITTER_NAME="Fixture",
               GIT_AUTHOR_EMAIL="test@example.org", GIT_COMMITTER_EMAIL="test@example.org")

    def git(*args):
        return subprocess.check_output(["git", "-C", source, *args], env=env, text=True).strip()

    git("init", "-q", "-b", "developer", "--object-format=sha1")
    files = {
        "Assets/template.txt": "BasisVR fixture\n",
        "Assets/template.txt.meta": "fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\n",
        "ProjectSettings/ProjectVersion.txt": "m_EditorVersion: 6000.0.0f1\n",
        "Packages/manifest.json": '{"dependencies":{}}',
        "Packages/com.basis.framework/package.json":
            '{"name":"com.basis.framework","version":"1.0.0","dependencies":{"com.basis.sdk":"1.0.0"}}',
        "Packages/com.basis.sdk/package.json": '{"name":"com.basis.sdk","version":"1.0.0"}',
        "Packages/com.extra/package.json": '{"name":"com.extra","version":"1.0.0"}',
    }
    if preset:
        for entry in preset["packages"]:
            name = entry["id"]
            files[f"Packages/{name}/package.json"] = json.dumps({"name": name, "version": "1.0.0"})
    for name, value in files.items():
        path = source / "Basis" / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(value.encode())
    git("add", ".")
    git("commit", "-qm", "BasisVR Project")
    first = git("rev-parse", "HEAD")
    (source / "Basis/Packages/com.basis.sdk/version.txt").write_text("second revision")
    git("add", ".")
    git("commit", "-qm", "Update SDK")
    return first, git("rev-parse", "HEAD")


def golden(reports):
    result = {}
    for scenario in ("game", "template", "content", "existing"):
        record = json.loads((reports / f"{scenario}.json").read_text())
        reference = record["reports"]["reference"]
        # Both BPM JSON files contain the ephemeral port. The live comparison
        # still checks them byte for byte, along with the entire workspace.
        stable = {key: value for key, value in reference["entries"].items()
                  if not key.startswith(".basisdev/") and key not in ("bpm-lock.json", "bpm-manifest.json")}
        result[scenario] = {"entries": stable, "sparse_paths": reference["git"]["sparse_paths"]}
    return result


def check_golden(actual, expected):
    for key in ("fixture", "upstream", "preset"):
        if actual.get(key) != expected.get(key):
            raise ValueError(f"Unexpected {key}: {actual.get(key)}")
    for scenario, result in actual["scenarios"].items():
        if result != expected["scenarios"].get(scenario):
            raise ValueError(f"{scenario} differs from upstream golden: {result}")


def run(directory, reports, preset, baseline, write):
    source = directory / "source"
    revision, update = create_source(source, preset)

    class Handler(socketserver.BaseRequestHandler):
        def handle(self):
            subprocess.run(["git", "daemon", "--inetd", "--export-all", "--base-path=" + str(directory),
                            str(source)], stdin=self.request, stdout=self.request, timeout=30)

    with socketserver.ThreadingTCPServer(("127.0.0.1", 0), Handler) as server:
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            cfg = json.loads((TOOLS / "basisvr-differential.example.json").read_text())
            cfg.update(packages=["com.basis.framework"], basis_revision=revision,
                       basis_url=f"git://127.0.0.1:{server.server_address[1]}/source")
            if preset:
                cfg["fixture_preset"] = preset
            config = directory / "fixture.json"
            config.write_text(json.dumps(cfg))
            subprocess.run([sys.executable, TOOLS / "basisvr-differential.py", "--config", config,
                            "--out", reports], check=True)
            actual = {"upstream": cfg["reference_commit"], "fixture": revision,
                      "scenarios": golden(reports)}
            if preset:
                actual["preset"] = preset
            if not write:
                check_golden(actual, json.loads(baseline.read_text()))
            subprocess.run([sys.executable, TOOLS / "basisvr-lifecycle.py", config, update, reports], check=True)
            if write:
                with write.open("x") as stream:
                    json.dump(actual, stream, indent=2)
                    stream.write("\n")
                print(f"Wrote upstream golden to {write}")
        finally:
            server.shutdown()
            thread.join()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, help="New directory for creation and lifecycle reports")
    parser.add_argument("--preset", type=Path, help="Local checkout-backed preset JSON")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--golden", type=Path, help="Compare against this golden")
    group.add_argument("--write-golden", type=Path, help="Write a new upstream golden after successful comparisons")
    options = parser.parse_args()
    if options.write_golden and options.write_golden.exists():
        parser.error("Choose a new golden file")
    if options.preset and not (options.golden or options.write_golden):
        parser.error("Specify --golden or --write-golden for this preset")
    preset = read_preset(options.preset) if options.preset else None
    with tempfile.TemporaryDirectory() as temp:
        run(Path(temp), options.out or Path(temp) / "reports", preset,
            options.golden or TOOLS / "basisvr-fixture.golden.json", options.write_golden)
