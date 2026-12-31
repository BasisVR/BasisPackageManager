#!/usr/bin/env python3
"""Compare pinned upstream and multi-engine BPM BasisVR project creation."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

SCENARIOS = ("game", "template", "content", "existing")


def digest(path):
    with path.open("rb") as stream:
        h = hashlib.sha256()
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            h.update(chunk)
        return h.hexdigest()


def inventory(root):
    entries = {}

    def visit(folder):
        for path in folder.iterdir():
            rel = path.relative_to(root).as_posix()
            if path.is_symlink():
                entries[rel] = "link:" + os.readlink(path)
            elif rel == ".basisdev/basis.git/objects" or re.fullmatch(
                    r"\.basisdev/basis\.git/worktrees/[^/]+/index", rel):
                continue
            elif path.is_dir():
                entries[rel] = "directory"
                visit(path)
            elif path.is_file():
                entries[rel] = digest(path)
            else:
                raise ValueError(f"Unsupported entry {rel}")
    visit(root)
    return entries


def git_state(root):
    checkout = root / ".basisdev" / "Basis"
    if not (checkout / ".git").is_file():
        raise ValueError("Missing Basis worktree")

    def git(*args):
        return subprocess.check_output(["git", "-C", str(checkout), *args], text=True)
    return {"head": git("rev-parse", "HEAD").strip(),
            "origin": git("remote", "get-url", "origin").strip(),
            "sparse_paths": sorted(git("sparse-checkout", "list").splitlines()),
            "index_entries": git("ls-files", "--stage").splitlines(),
            "head_tree": git("ls-tree", "-r", "--full-tree", "HEAD").splitlines()}


def verify_checkout(cfg, state):
    if state["head"] != cfg["basis_revision"] or state["origin"] != cfg["basis_url"]:
        raise ValueError(f"Unexpected Basis checkout {state['origin']} at {state['head']}, "
                         f"expected {cfg['basis_url']} at {cfg['basis_revision']}")


def validate(root, cfg, scenario, state, *, disabled=()):
    def read(name):
        return json.loads((root / name).read_bytes())
    revision = cfg["basis_revision"]
    verify_checkout(cfg, state)
    manifest, lock = read("bpm-manifest.json"), read("bpm-lock.json")
    for name, data in (("manifest", manifest), ("lock", lock)):
        pin = data["checkouts"]["Basis"]
        if pin["commit"] != revision or pin["url"] != cfg["basis_url"]:
            raise ValueError(f"Wrong Basis pin in {name}")
    if set(manifest["packages"]) != set(cfg["packages"]):
        raise ValueError("Unexpected direct package selection")
    if preset := cfg.get("fixture_preset"):
        if "../fixture-preset.json" not in (manifest.get("presets") or []):
            raise ValueError("Missing fixture preset in manifest")
        if not all(entry["id"] in lock["packages"] for entry in preset["packages"]):
            raise ValueError("Missing fixture preset package in lock")
    dependencies = read("Packages/manifest.json")["dependencies"]
    if not (set(cfg["packages"]) - set(disabled)).issubset(lock["packages"]):
        raise ValueError("Missing direct package in lock")
    for package, entry in lock["packages"].items():
        folder = entry["folder"]
        if dependencies[package] != "file:../.basisdev/Basis/" + folder:
            raise ValueError(f"Wrong Packages mount for {package}")
        if read(Path(".basisdev/Basis") / folder / "package.json")["name"] != package:
            raise ValueError(f"Wrong package at {folder}")
    tracking = manifest.get("settings", {}).get("template")
    if tracking != ("Basis" if scenario == "content" else None):
        raise ValueError("Unexpected template tracking")
    if scenario in ("content", "template"):
        if not (root / "ProjectSettings/ProjectVersion.txt").is_file() or not any(
                (root / "Assets").rglob("*.meta")):
            raise ValueError("Missing BasisVR project template files")
    if scenario == "existing":
        for rel, data in cfg["existing_files"].items():
            if rel != "Packages/manifest.json" and (root / rel).read_bytes() != data.encode():
                raise ValueError(f"User file changed: {rel}")


def build_info(cli, commit):
    hashes = {}
    for name in ("basispm.dll", "BasisPM.Core.dll"):
        assembly = cli.with_name(name)
        if b"+" + commit.encode() not in assembly.read_bytes():
            raise ValueError(f"{assembly} lacks expected build ID {commit}")
        hashes[name] = digest(assembly)
    return {"commit": commit, "hashes": hashes}


def compare(left, right):
    for section in ("entries", "git"):
        a, b = left[section], right[section]
        for key in sorted(a.keys() | b.keys()):
            if key not in b:
                yield f"Missing {section}: {key}"
            elif key not in a:
                yield f"Extra {section}: {key}"
            elif a[key] != b[key]:
                yield f"Changed {section}: {key}"


def preset_flags(cfg, directory):
    if not cfg.get("fixture_preset"):
        return []
    path = directory / "fixture-preset.json"
    path.write_text(json.dumps(cfg["fixture_preset"]))
    return ["--preset", str(path)]


def run_case(cfg, scenario, builds, scratch):
    project = scratch / "project"
    flags = ["--content" if scenario == "content" else "--game"]
    if scenario == "template":
        flags.append("--copy-template")
    flags.extend(["--packages", ",".join(cfg["packages"]), "--basis", cfg["basis_url"],
                  "--at", cfg["basis_revision"]])
    flags.extend(preset_flags(cfg, scratch))
    reports = {}
    for label, cli in builds.items():
        if scenario == "existing":
            for rel, content in cfg["existing_files"].items():
                target = (project / rel).resolve()
                if project not in target.parents:
                    raise ValueError(f"Unsafe seed path {rel}")
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(content.encode())
        home = scratch / label
        home.mkdir()
        env = dict(os.environ, HOME=str(home), XDG_CONFIG_HOME=str(home / ".config"),
                   XDG_DATA_HOME=str(home / ".local/share"), XDG_CACHE_HOME=str(home / ".cache"),
                   DOTNET_ROLL_FORWARD="Major", DOTNET_CLI_TELEMETRY_OPTOUT="1")
        engine = [] # engine = ["--engine", ...] if label == "candidate" else []
        argv = ["dotnet", str(cli), "init-project", str(project), *engine, *flags]
        print(scenario, label, argv, flush=True)
        subprocess.run(argv, env=env, check=True)
        state = git_state(project)
        validate(project, cfg, scenario, state)
        reports[label] = {"argv": argv, "git": state, "entries": inventory(project)}
        shutil.rmtree(project)
    return reports


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", required=True)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--scenario", choices=SCENARIOS)
    args = parser.parse_args()
    cfg = json.loads(Path(args.config).read_text())
    builds = {label: Path(os.environ[key]).resolve().with_name("basispm.dll")
              for label, key in (("reference", "UPSTREAM_BASISPM"), ("candidate", "MULTI_ENGINE_BASISPM"))}
    for key in ("reference_commit", "candidate_commit", "basis_revision"):
        if not re.fullmatch("[0-9a-f]{40}", cfg[key]):
            parser.error(f"Expected full commit for {key}")
    if cfg["reference_commit"] == cfg["candidate_commit"]:
        parser.error("Expected different BPM commits")
    if builds["reference"].samefile(builds["candidate"]):
        parser.error("Use two distinct builds")
    info = {label: build_info(cli, cfg[label + "_commit"]) for label, cli in builds.items()}
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=False)
    failed = False
    for scenario in ([args.scenario] if args.scenario else SCENARIOS):
        with tempfile.TemporaryDirectory(dir=out) as scratch:
            reports = run_case(cfg, scenario, builds, Path(scratch))
        differences = list(compare(reports["reference"], reports["candidate"]))
        record = dict(config=cfg, builds=info, reports=reports, differences=differences)
        (out / f"{scenario}.json").write_text(json.dumps(record, indent=2, sort_keys=True) + "\n")
        count = sum(bool(re.fullmatch("[0-9a-f]{64}", value)) for value in reports["reference"]["entries"].values())
        print(f"{scenario}: {count} reference files, {len(differences)} differences", flush=True)
        for difference in differences:
            print(difference)
        failed |= bool(differences)
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
