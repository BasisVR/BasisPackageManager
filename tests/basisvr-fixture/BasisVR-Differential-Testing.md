# BasisVR project creation compatibility

For a local comparison with automatic builds, follow the [one-command fixture instructions](../tests/basis-fixture/README.md). The manual steps below also support real Basis downloads.

Run these checks from the repository root on Linux with Python 3.10+, Git and the .NET SDK on PATH. The live comparison invokes two published BPM CLIs. This check uses hashes. A game engine is not needed.

## Prepare the builds

Use clean checkouts of the commits in [the example configuration](../tests/basis-fixture/basisvr-differential.example.json). For example, with both commits available locally, start in a shell with a fresh temporary directory.

```sh
lab=$(mktemp -d)
git worktree add --detach "$lab/upstream" fe48a3e7b7084e1a8cfd576ede70ca94239ee97f
git worktree add --detach "$lab/candidate" 8ebd67aaa3f5588be626aa4cb7c4ecea38b2cead
dotnet publish "$lab/upstream/src/BasisPM.Cli" -c Release -o "$lab/ref"
dotnet publish "$lab/candidate/src/BasisPM.Cli" -c Release -o "$lab/new"
export UPSTREAM_BASISPM="$lab/ref/basispm.dll"
export MULTI_ENGINE_BASISPM="$lab/new/basispm.dll"
```

The harness runs each published `basispm.dll` with `dotnet` and permits major runtime roll-forward. It checks for the expected commit suffix in both CLI and Core DLLs and records SHA-256 hashes. This catches stale builds and mixed publish directories. Embedded IDs cannot establish that a build came from a clean checkout. To evaluate a newer build, update the candidate pin and rebuild it.

## Run the checks

```sh
python3 tests/basis-fixture/test_basisvr_differential.py
python3 tests/basis-fixture/basisvr-differential.py --config tests/basis-fixture/basisvr-differential.example.json --out "$lab/results"
```

The first command exercises the verifier with deliberate differences and needs only Git and Python. The second downloads real Basis data. Use a new output directory and optionally add `--scenario game`, `template`, `content` or `existing` to run just one case. Each completed comparison produces a JSON file with both commands, inputs, build evidence, inventories, Git state and differences. A command failure, invalid project or mismatch exits nonzero.

The earlier configurable command arrays and disposable project path have been replaced by fixed creation scenarios. Both builds use identical inputs and a common project path inside a temporary directory. Each invocation gets a fresh home and XDG directories. Only one project exists at a time and temporary projects are removed after use.

## What a match means

- The harness checks the requested Basis origin and commit against Git, the manifest and lock. It verifies direct package selection, each locked package's manifest.json mount and package name, and template tracking. Content and template projects must have a project version and asset metadata. Existing projects must preserve the seeded user files byte for byte. The package manifest is expected to change and is compared across builds.
- Every regular file is hashed, including hidden files, metadata, materialized package contents, BPM JSON and settings. Empty directories and symlink targets are compared too. File permissions and timestamps are outside this comparison.
- Git object storage can be packed differently. The raw worktree index includes volatile filesystem data. Only those two locations are skipped. The comparison covers HEAD, origin, sparse paths, staged modes and object IDs, and the entire committed HEAD tree. Other Git administrative files are still compared, so remote ref changes can cause a difference worth inspecting.
- A plain game supplies package configuration. Use the template and content cases to exercise copied assets and settings. The existing case seeds a small user project. All cases use explicit packages. Default package selection, contributor clones, registry installs and editor import, compilation and runtime behavior are separate checks.

After inspecting results, remove the two temporary worktrees with `git worktree remove "$lab/upstream"` and `git worktree remove "$lab/candidate"`.

## Small Git fixture and upstream golden

After preparing the same builds, run `python3 tests/basis-fixture/basisvr-fixture.py --out "$lab/fixture-results"`. It needs Git's daemon subcommand and a loopback socket. The fixture creates a deterministic repository, serves it on an ephemeral port on 127.0.0.1, runs all four cases and removes the temporary data. No external Basis download is needed.

The fixture selects only the framework. Its SDK dependency must appear in the sparse checkout and an unrelated package must stay out. The [golden inventory](../tests/basis-fixture/basisvr-fixture.golden.json) records the upstream and fixture commits, sparse paths and stable project entries from the upstream reports. The golden excludes workspace internals and the two BPM JSON files containing the ephemeral port. The paired live comparison still checks those files, including the port, for equality. To review a new baseline, inspect the upstream entries produced by `golden()` against the current file before updating it. The test never rewrites the baseline.

## Verified creation results

With upstream `fe48a3e`, candidate `8ebd67a` and Basis `63b4e3c` (full IDs in the example), the Linux CLI runs requested both framework and SDK. All four comparisons matched. Counts include the materialized Basis workspace and compared Git administrative files.

| Scenario | Regular files hashed per build | Root Assets metadata files | Root ProjectSettings files | Sparse paths |
| --- | ---: | ---: | ---: | ---: |
| Game | 6,490 | 0 | 0 | 22 |
| Game with template | 6,731 | 115 | 33 | 22 |
| Content | 6,971 | 115 | 33 | 24 |
| Existing game | 6,493 | 0 | 2 | 22 |

Each checkout contained 10,706 staged entries and 10,706 HEAD tree entries. Content also kept the source Assets and ProjectSettings in the sparse checkout.

During verifier review, a temporary wrapper changed one GUID digit in the candidate fixture's `Assets/template.txt.meta` after creation. The full run exited 1, identified that path and reported zero differences in the other three scenarios. In a separate run a wrong transitive SDK mount in the upstream project failed validation before comparison.

## Lifecycle and upstream project takeover

The same local fixture command runs three sequences against two commits. The initial commit is deliberately behind remote HEAD. The second adds an SDK marker file. The upstream CLI runs the baseline. The candidate then runs the same sequence on its own project and on a fresh project created by upstream. In the takeover case the candidate first opens the existing project with `manifest`. It never initializes it again.

Each sequence checks creation, opening, adding a one-package preset, disabling and enabling its package, removing the preset, pinning the second commit, restoring after deleting the disposable `.basisdev` workspace, and restoring again. The test requires the disabled override, checks the package lock and manifest.json mount at each step, and verifies the new SDK file after pin and restore. Opening and repeating restore must leave the inventory and Git state unchanged.

The lifecycle fixture fixes Git's committer date so raw HEAD reflog timestamps match across runs. It directs catalog requests to an unused loopback port to exercise the embedded fallback. Package addition and removal use checkout-backed presets, so this covers BPM resolution and mounting without testing registry downloads.

The reports `upstream.json`, `from-candidate.json` and `from-reference.json` contain per-step build hashes, commit IDs, arguments, project entries and Git state. Both candidate paths matched all nine upstream checkpoints at the pins above. These lifecycle results use the small Git fixture. The four creation comparisons above use real Basis.

## Live Basis game validation

A separate Linux CLI comparison used upstream `fe48a3e7b7084e1a8cfd576ede70ca94239ee97f` and Basis `4191a139dea8ca50711edcd4e1bcf8256666bc43`. Both commands omitted `--packages` so BPM selected the default set. The second case also requested the live Basis Labs preset. To reproduce the inputs, run each command in a fresh destination for each published CLI.

```sh
basis=https://github.com/BasisVR/Basis.git
pin=af9710b02c54b5889734264f9d07473f6b43d64e
dotnet "$cli" init-project "$project" --game --basis "$basis" --at "$pin"
dotnet "$cli" init-project "$labs_project" --game --basis "$basis" --at "$pin" --preset basis-labs
```

| Selection | Direct packages | Preset packages | Locked and mounted | Regular files outside Git metadata per build |
| --- | ---: | ---: | ---: | ---: |
| Default game | 37 | 0 | 37 | 10,521 |
| Basis Labs | 37 | 42 | 79 | 18,728 |

The [registry feed](https://basisvr.org/packages/packagelists.json) can change independently of the Basis pin. Its SHA-256 during validation was `1645bacc1841a0b4fcc741e9f57c7f83dde0bd6cd81f18ac51d13e5d20c8919c` and a backup of this copy is saved at tests/basis-fixture/tested-packagelists.json. All 42 preset IDs and requested versions matched the feed.

Both comparisons passed again with isolated download caches and fresh home directories, using the same project path for each build in turn. All project and package files matched byte for byte, including the BPM manifest, lock and manifest.json mounts. The Basis checkout matched the requested revision with 36 sparse paths. The only raw differences found by the inventory were Git index files in external package clones. Those indexes include filesystem metadata. Comparing the staged paths, modes, object IDs and stages with `git ls-files --stage` produced identical results. Each external checkout also matched its locked commit. The default game included one external clone for Valve OpenXR and Labs had 43 external clones in total.

This validation exercised package installation through the CLI. Engine editor import and compilation remain separate checks.
