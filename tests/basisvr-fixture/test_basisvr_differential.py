"""Negative controls for the BasisVR differential harness. No network or SDK needed."""
import json
from pathlib import Path
import runpy
import subprocess
import tempfile
import unittest

harness = runpy.run_path(str(Path(__file__).with_name("basisvr-differential.py")))


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def snapshot(self):
        return {"entries": harness["inventory"](self.root), "git": {}}

    def test_project_differences(self):
        assets = self.root / "Assets"
        assets.mkdir()
        meta = assets / "thing.meta"
        meta.write_bytes(b"guid: 1234\r\n")
        empty = assets / "Empty"
        empty.mkdir()
        lock = self.root / "bpm-lock.json"
        lock.write_bytes(b"{}")
        package = self.root / ".basisdev/Basis/Basis/Packages/example/package.json"
        package.parent.mkdir(parents=True)
        package.write_bytes(b"{}")
        before = self.snapshot()
        self.assertEqual([], list(harness["compare"](before, self.snapshot())))
        meta.write_bytes(b"guid: 1234\n")
        empty.rmdir()
        lock.unlink()
        package.write_bytes(b"{ }")
        (assets / "new").touch()
        self.assertCountEqual([
            "Changed entries: Assets/thing.meta",
            "Missing entries: Assets/Empty",
            "Missing entries: bpm-lock.json",
            "Changed entries: .basisdev/Basis/Basis/Packages/example/package.json",
            "Extra entries: Assets/new",
        ], harness["compare"](before, self.snapshot()))

    def test_broken_link_target(self):
        link = self.root / "mount"
        link.symlink_to("one")
        before = self.snapshot()
        link.unlink()
        link.symlink_to("two")
        self.assertEqual(["Changed entries: mount"], list(harness["compare"](before, self.snapshot())))

    def test_missing_checkout_cannot_match(self):
        with self.assertRaisesRegex(ValueError, "Missing Basis"):
            harness["git_state"](self.root)

    def test_mixed_publish_directory(self):
        cli = self.root / "basispm.dll"
        cli.write_bytes(b"0.1.0+" + b"a" * 40)
        (self.root / "BasisPM.Core.dll").write_bytes(b"0.1.0+" + b"b" * 40)
        with self.assertRaisesRegex(ValueError, "BasisPM.Core.dll"):
            harness["build_info"](cli, "a" * 40)

    def test_invalid_reference_is_rejected_before_comparison(self):
        def write(rel, data):
            path = self.root / rel
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(json.dumps(data))

        cfg = {"basis_url": "git://localhost/source", "basis_revision": "a" * 40,
               "packages": ["framework"]}
        state = {"origin": cfg["basis_url"], "head": cfg["basis_revision"]}
        pin = {"Basis": {"url": state["origin"], "commit": state["head"]}}
        write("bpm-manifest.json", {"checkouts": pin, "packages": {"framework": {}}})
        packages = {}
        mounts = {}
        for name in ("framework", "sdk"):
            folder = "Basis/Packages/" + name
            packages[name] = {"folder": folder}
            mounts[name] = "file:../.basisdev/Basis/" + folder
            write(f".basisdev/Basis/{folder}/package.json", {"name": name})
        write("bpm-lock.json", {"checkouts": pin, "packages": packages})
        write("Packages/manifest.json", {"dependencies": mounts})
        validate = harness["validate"]
        validate(self.root, cfg, "game", state)
        with self.assertRaisesRegex(ValueError, "Unexpected Basis checkout"):
            validate(self.root, cfg, "game", dict(state, head="b" * 40))
        with self.assertRaisesRegex(ValueError, "template tracking"):
            validate(self.root, cfg, "content", state)
        with_preset = dict(cfg, fixture_preset={"packages": [{"id": "com.demo"}]})
        with self.assertRaisesRegex(ValueError, "Missing fixture preset in manifest"):
            validate(self.root, with_preset, "game", state)
        write("bpm-manifest.json", {"checkouts": pin, "packages": {"framework": {}},
                                    "presets": ["../fixture-preset.json"]})
        with self.assertRaisesRegex(ValueError, "Missing fixture preset package"):
            validate(self.root, with_preset, "game", state)
        mounts["sdk"] = mounts["framework"]
        write("Packages/manifest.json", {"dependencies": mounts})
        with self.assertRaisesRegex(ValueError, "Wrong Packages mount for sdk"):
            validate(self.root, cfg, "game", state)

    def test_golden_rejects_changed_preset_even_with_same_inventory(self):
        fixture = runpy.run_path(str(Path(__file__).with_name("basisvr-fixture.py")))
        original = {"fixture": "abc", "upstream": "def", "scenarios": {}, "preset": {"id": "old"}}
        with self.assertRaisesRegex(ValueError, "Unexpected preset"):
            fixture["check_golden"](dict(original, preset={"id": "new"}), original)

    def test_local_preset_rejects_external_and_reserved_packages(self):
        fixture = runpy.run_path(str(Path(__file__).with_name("basisvr-fixture.py")))
        path = self.root / "preset.json"
        for package, version in [("com.extra", "checkout:Basis"), ("../bad", "checkout:Basis"),
                                 ("com.demo", "1.0.0")]:
            path.write_text(json.dumps({"id": "demo", "packages": [{"id": package, "version": version}]}))
            with self.assertRaises(ValueError):
                fixture["read_preset"](path)

    def make_checkout(self):
        repo = self.root / ".basisdev/basis.git"
        checkout = self.root / ".basisdev/Basis"
        def git(folder, *args):
            subprocess.run(["git", "-C", folder, *args], check=True, capture_output=True)
        git(self.root, "init", "--bare", str(repo))
        git(repo, "remote", "add", "origin", str(repo))
        git(repo, "worktree", "add", "-b", "fixture", str(checkout))
        (checkout / "asset").write_bytes(b"asset")
        git(checkout, "add", "asset")
        git(checkout, "-c", "user.name=Fixture", "-c", "user.email=test@example.org",
            "-c", "commit.gpgsign=false", "commit", "-m", "fixture")
        git(checkout, "sparse-checkout", "init", "--cone")
        return checkout

    def test_identical_wrong_checkouts_fail_requested_pin(self):
        checkout = self.make_checkout()
        first = harness["git_state"](self.root)
        subprocess.run(["git", "-C", checkout, "-c", "user.name=Fixture", "-c",
                        "user.email=test@example.org", "-c", "commit.gpgsign=false",
                        "commit", "--allow-empty", "-qm", "second"], check=True)
        second = harness["git_state"](self.root)
        self.assertEqual(first["head_tree"], second["head_tree"])
        self.assertNotEqual(first["head"], second["head"])
        cfg = dict(basis_url=first["origin"], basis_revision=second["head"])
        harness["verify_checkout"](cfg, second)
        cfg["basis_revision"] = first["head"]
        with self.assertRaisesRegex(ValueError, "Unexpected Basis checkout"):
            harness["verify_checkout"](cfg, second)

    def test_index_change_without_working_file_change(self):
        checkout = self.make_checkout()
        def git(folder, *args):
            subprocess.run(["git", "-C", folder, *args], check=True, capture_output=True)
        before = harness["git_state"](self.root)
        git(checkout, "update-index", "--chmod=+x", "asset")
        after = harness["git_state"](self.root)
        self.assertEqual(["Changed git: index_entries"], list(harness["compare"](
            {"entries": {}, "git": before}, {"entries": {}, "git": after})))


if __name__ == "__main__":
    unittest.main()
