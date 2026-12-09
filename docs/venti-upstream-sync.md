# Upstream Sync Routine (`mitchdenny/hex1b` -> `ChilliCream/hex1b`)

This repository is Venti's public fork of `mitchdenny/hex1b` and uses a two-branch layout:

- **`main`**: Untouched fast-forward mirror of `mitchdenny/hex1b` `main`. Never commit fork-only changes directly to `main`.
- **`main-venti`**: Default branch containing Venti's CI, bug fixes, and performance patches. Venti consumes `main-venti` via the `external/hex1b` git submodule.

Future Venti-specific workflow files use the `venti-` prefix (for example `.github/workflows/venti-ci.yml`, `scripts/venti-sync-upstream.sh`, `docs/venti-upstream-sync.md`) so upstream syncs never collide with upstream files.

## Cadence

Run an upstream sync:
- At every new upstream release tag on `mitchdenny/hex1b`, and
- At least weekly.

## How to Run a Sync

From any checkout or worktree of `ChilliCream/hex1b`:

1. **Preview the sync (read-only):**

   ```bash
   ./scripts/venti-sync-upstream.sh --dry-run
   ```

   This fetches `origin` and `upstream`, checks that `origin/main` can fast-forward cleanly to `upstream/main`, and prints:
   - Incoming upstream release tags and commits (`origin/main-venti..upstream/main`), and
   - Current fork-only commits on `main-venti` (`upstream/main..origin/main-venti`) so you can spot patches that upstream has absorbed.

2. **Execute the sync and open the PR:**

   ```bash
   ./scripts/venti-sync-upstream.sh
   ```

   This:
   - Fast-forwards `ChilliCream/hex1b:main` to `mitchdenny/hex1b:main` (refusing if `origin/main` diverged).
   - If `main-venti` is behind `upstream/main`, creates branch `sync/upstream-<short-sha>` off `origin/main-venti` in a temporary worktree and merges `upstream/main` with `--no-ff` (preserving fork commit history rather than rebasing).
   - Pushes `sync/upstream-<short-sha>` to `origin` and opens a PR targeting `main-venti` containing the incoming commits, release tags, and current fork-only patches.

## Handling Conflicts or Absorbed Fork Fixes

- **Merge conflicts**: `venti-sync-upstream.sh` stops with exit code `2`, prints the conflicted files, and leaves the merge worktree intact with the exact follow-up commands to resolve, commit, push, and open the PR.
- **Absorbed upstream fixes**: If the PR checklist shows a fork-only fix was merged or superseded upstream in this sync, revert/drop the redundant fork diff during conflict resolution (or in a follow-up PR to `main-venti`) once verified by `Venti CI`.

## After the Sync PR Merges

Once `Venti CI` (`test (ubuntu-latest)`, `test (macos-15)`, `test (windows-latest)`) passes and the PR is merged into `main-venti`:

1. Bump the `external/hex1b` submodule pointer in `ChilliCream/venti` to the merged `main-venti` commit.
2. Delete the merged `sync/upstream-<short-sha>` branch if not auto-deleted.

## Why This Uses a Script + User/Agent `gh` PR Instead of a `GITHUB_TOKEN` Workflow

Pull requests created with the default GitHub Actions `GITHUB_TOKEN` do not trigger `pull_request` CI workflows (`Venti CI`), which the `Protect main-venti` ruleset requires before merging. Running `scripts/venti-sync-upstream.sh` pushes under normal authenticated Git/GitHub CLI credentials so `Venti CI` runs automatically on every sync PR and upstream `.github/workflows/*` updates can also be pushed cleanly.
