# BasisVR compatibility tests

From the repository root, compare the current commit against the pinned upstream BPM revision with one command.

```sh
bash tests/basisvr-fixture/run-basisvr-fixture.sh
```

## Requirements

- Linux with Bash, tar, Python 3.10 or newer, and Git with the `git daemon` subcommand. The fixture opens a temporary loopback listener.
- A .NET SDK on PATH capable of publishing the CLI for .NET 9. The first build may need access to NuGet. The harness sets `DOTNET_ROLL_FORWARD=Major` when launching each CLI, so a newer major runtime can be used.
- Both Git revisions available locally. The reference is pinned in [basisvr-differential.example.json](basisvr-differential.example.json). If a shallow clone lacks that commit, fetch the missing history first.
- No game engine is needed

No environment variables need to be set by hand. The fixture runs without any engine or a download of BasisVR/Basis.

## Choose a candidate and report directory

```sh
bash tests/basisvr-fixture/run-basisvr-fixture.sh main ./basisvr-reports
```

The first argument accepts a local branch, remote-tracking ref or commit ID and defaults to `HEAD`. The second defaults to `basisvr-results-<first 12 characters of the candidate SHA>` in the current directory. Choose a new directory for each run. To repeat a comparison exactly, use the full candidate SHA printed at startup.

The runner uses the test scripts in this checkout. It runs the verifier tests, publishes both CLIs from clean Git archives and sets the candidate ID in a temporary copy of the configuration. Uncommitted BPM source edits are excluded. The runner removes temporary builds on exit and leaves the reports in place.

## Check the results

A successful run exits with code zero. Look for four creation comparisons with zero differences and 18 matched lifecycle checkpoints.

- `game.json`, `template.json`, `content.json` and `existing.json` record the creation comparisons. The fixture also checks the reference against the committed golden inventory.
- `upstream.json` records the upstream lifecycle. Compare it with `from-candidate.json` for candidate-created projects and `from-reference.json` for upstream projects opened and modified by the candidate.

The fixture explicitly selects the framework and verifies its SDK dependency. It does not exercise implicit package selection or the Basis Labs preset. See [BasisVR differential testing](../docs/basisvr-differential-testing.md) for the separate real-repository comparison and the inventory rules.

## Regenerate a golden inventory

The fixture creates a fresh two-commit Git repository every run. A golden file records the stable upstream inventory to compare against on future runs. To regenerate it after changing the fixture or upstream pin, write a new file first.

```sh
bash tests/basisvr-fixture/run-basisvr-fixture.sh --write-golden ./new-golden.json HEAD ./regeneration
diff -u tests/basisvr-fixture/basisvr-fixture.golden.json ./new-golden.json
```

Review any differences before replacing the tracked file. Generation skips comparison with the previous golden but still requires the upstream and candidate outputs to match across creation and lifecycle checks. Only upstream creation data goes into the inventory. The command refuses to overwrite an existing file.

## Exercise a new local preset

Copy [basisvr-preset.example.json](basisvr-preset.example.json) and edit the package list. The fixture generates a minimal BPM package for each additional ID and passes the preset file to both CLIs via `init-project --preset`. Use unique lowercase dotted package IDs with version `checkout:Basis`. The fixture reserves `com.basis.framework`, `com.basis.sdk` and `com.extra` for dependency and lifecycle checks.

Generate a separate golden for that preset, then verify it on a second run.

```sh
bash tests/basisvr-fixture/run-basisvr-fixture.sh --preset tests/basisvr-fixture/basisvr-preset.example.json \
  --write-golden ./demo-golden.json HEAD ./demo-first
bash tests/basisvr-fixture/run-basisvr-fixture.sh --preset tests/basisvr-fixture/basisvr-preset.example.json \
  --golden ./demo-golden.json HEAD ./demo-repeat
```

Keep the preset JSON and its reviewed golden together for repeat runs. The harness checks the preset reference in the BPM manifest, every requested package in the lock and its manifest.json mount. This local test does not download registry packages or reproduce the contents of a live Basis Labs installation.
