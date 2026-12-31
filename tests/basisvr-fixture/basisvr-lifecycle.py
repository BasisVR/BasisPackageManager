"""Compare local fixture lifecycle steps, including takeover of an upstream project."""
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile

diff = runpy.run_path(str(Path(__file__).with_name("basisvr-differential.py")))


def exercise(root, cfg, update, creator, client):
    assert(len(str(root)) > 5)
    project = root / "project"
    home = root / "home"
    settings = home / ".config/BasisPM/settings.json"
    settings.parent.mkdir(parents=True)
    settings.write_text(json.dumps({"CatalogUrl": "http://127.0.0.1:1/catalog.json"}))
    env = dict(os.environ, HOME=str(home), XDG_CONFIG_HOME=str(home / ".config"),
               XDG_DATA_HOME=str(home / ".local/share"), XDG_CACHE_HOME=str(home / ".cache"),
               DOTNET_ROLL_FORWARD="Major", GIT_COMMITTER_DATE="2024-01-02T00:00:00Z")
    env.pop("BASISPM_PROJECT", None)
    extra = "com.extra"
    preset = root / "extra.json"
    preset.write_text(json.dumps({"id": "extra", "name": "extra",
                                  "packages": [{"id": extra, "version": "checkout:Basis"}]}))
    engine = [] # engine = ["--engine", ...] if creator == "candidate" else []
    revision = cfg["basis_revision"]
    reports = {}

    def step(name, *args, active=False):
        label = creator if name == "create" else client
        cli = Path(os.environ["UPSTREAM_BASISPM" if label == "reference" else "MULTI_ENGINE_BASISPM"])
        cli = cli.resolve().with_name("basispm.dll")
        build = diff["build_info"](cli, cfg[label + "_commit"])
        print(label, name, flush=True)
        subprocess.run(["dotnet", cli, *args], env=env, check=True,
                       cwd=root if name == "create" else project)
        state = diff["git_state"](project)
        manifest = json.loads((project / "bpm-manifest.json").read_bytes())
        packages = list(cfg["packages"])
        if name == "disable":
            packages.append(extra)
            if manifest["packages"][extra]["enabled"] != "no":
                raise ValueError("Missing disabled override")
        expected = dict(cfg, packages=packages, basis_revision=revision)
        diff["validate"](project, expected, "game", state,
                         disabled=[extra] if name == "disable" else [])
        lock = json.loads((project / "bpm-lock.json").read_bytes())["packages"]
        deps = json.loads((project / "Packages/manifest.json").read_bytes())["dependencies"]
        if (extra in deps) != active or (extra in lock) != active:
            raise ValueError(f"{name}: unexpected lock or mount for {extra}")
        reports[name] = {"build": build, "command": list(map(str, args)), "entries": diff["inventory"](project), "git": state}

    step("create", "init-project", project, "--game", *engine, "--packages", ",".join(cfg["packages"]),
         "--basis", cfg["basis_url"], "--at", revision, *diff["preset_flags"](cfg, root))
    step("open", "manifest")
    step("add", "add-preset", preset, active=True)
    step("disable", "disable-package", extra)
    step("enable", "enable-package", extra, active=True)
    step("remove", "remove-preset", preset)
    revision = update
    step("pin", "pin", revision, "--yes")
    marker = project / ".basisdev/Basis/Basis/Packages/com.basis.sdk/version.txt"
    if marker.read_text() != "second revision":
        raise ValueError("Pin did not update SDK")
    shutil.rmtree(project / ".basisdev")
    step("restore", "restore", "--yes")
    if marker.read_text() != "second revision":
        raise ValueError("Restore did not recover SDK")
    step("repeat", "restore", "--yes")
    for left, right in (("create", "open"), ("restore", "repeat")):
        changes = list(diff["compare"](reports[left], reports[right]))
        if changes:
            raise ValueError(f"{right} modified project: {changes}")
    shutil.rmtree(project)
    assert(len(str(home)) > 10)
    shutil.rmtree(home)
    return reports


def main(config, update, out):
    cfg = json.loads(Path(config).read_text())
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        baseline = exercise(root, cfg, update, "reference", "reference")
        (Path(out) / "upstream.json").write_text(json.dumps(baseline, indent=2))
        for creator in ("candidate", "reference"):
            reports = exercise(root, cfg, update, creator, "candidate")
            (Path(out) / f"from-{creator}.json").write_text(json.dumps(reports, indent=2))
            for name, expected in baseline.items():
                changes = list(diff["compare"](expected, reports[name]))
                if changes:
                    raise ValueError(f"{creator} creation, {name}: {changes}")
                print(f"{creator} creation, candidate {name}: matched")


if __name__ == "__main__":
    main(*sys.argv[1:])
