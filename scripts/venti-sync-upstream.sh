#!/usr/bin/env bash
set -euo pipefail

# Synchronizes ChilliCream/hex1b with mitchdenny/hex1b:
#   1. Fast-forwards ChilliCream/hex1b main to mitchdenny/hex1b main (never rewrites main).
#   2. Merges (never rebases) upstream/main into a sync branch off origin/main-venti.
#   3. Pushes the sync branch and opens (or updates) a PR targeting main-venti.
#   4. Lists incoming upstream commits/tags and current fork-only commits so absorbed
#      fork patches can be dropped in a follow-up or during merge.

usage() {
    cat <<'EOF'
Usage: venti-sync-upstream.sh [options]

Options:
  --dry-run                   Fetch and report sync status without pushing or creating a PR
  --origin-remote <name>      Fork remote name (default: origin)
  --upstream-remote <name>    Upstream remote name (default: upstream)
  --upstream-url <url>        Expected upstream URL (default: https://github.com/mitchdenny/hex1b.git)
  --repo <owner/name>         GitHub repository for gh PR commands (default: ChilliCream/hex1b)
  --worktree <dir>            Custom path for the temporary merge worktree
  -h, --help                  Show this help
EOF
}

ORIGIN_REMOTE="origin"
UPSTREAM_REMOTE="upstream"
UPSTREAM_URL="https://github.com/mitchdenny/hex1b.git"
REPO="ChilliCream/hex1b"
CUSTOM_WORKTREE=""
DRY_RUN=0

while [[ $# -gt 0 ]]; do
    case "$1" in
        --dry-run)
            DRY_RUN=1
            shift
            ;;
        --origin-remote)
            ORIGIN_REMOTE="${2:?Missing value for --origin-remote}"
            shift 2
            ;;
        --upstream-remote)
            UPSTREAM_REMOTE="${2:?Missing value for --upstream-remote}"
            shift 2
            ;;
        --upstream-url)
            UPSTREAM_URL="${2:?Missing value for --upstream-url}"
            shift 2
            ;;
        --repo)
            REPO="${2:?Missing value for --repo}"
            shift 2
            ;;
        --worktree)
            CUSTOM_WORKTREE="${2:?Missing value for --worktree}"
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "Unknown option: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

REPO_COMMON_DIR="$(git rev-parse --path-format=absolute --git-common-dir)"
REPO_ROOT="$(dirname "$REPO_COMMON_DIR")"

if ! git -C "$REPO_ROOT" remote get-url "$ORIGIN_REMOTE" >/dev/null 2>&1; then
    echo "Error: origin remote '$ORIGIN_REMOTE' does not exist in $REPO_ROOT" >&2
    exit 1
fi

if git -C "$REPO_ROOT" remote get-url "$UPSTREAM_REMOTE" >/dev/null 2>&1; then
    CURRENT_UPSTREAM_URL="$(git -C "$REPO_ROOT" remote get-url "$UPSTREAM_REMOTE")"
    NORM_CURRENT="${CURRENT_UPSTREAM_URL%.git}"
    NORM_EXPECTED="${UPSTREAM_URL%.git}"
    if [[ "$NORM_CURRENT" != "$NORM_EXPECTED" && "$NORM_CURRENT" != *"mitchdenny/hex1b"* ]]; then
        echo "Error: remote '$UPSTREAM_REMOTE' points to '$CURRENT_UPSTREAM_URL', expected '$UPSTREAM_URL'" >&2
        exit 1
    fi
else
    echo "Adding remote '$UPSTREAM_REMOTE' -> $UPSTREAM_URL"
    git -C "$REPO_ROOT" remote add "$UPSTREAM_REMOTE" "$UPSTREAM_URL"
fi

echo "Fetching '$ORIGIN_REMOTE' and '$UPSTREAM_REMOTE'..."
git -C "$REPO_ROOT" fetch "$ORIGIN_REMOTE" --prune
git -C "$REPO_ROOT" fetch "$UPSTREAM_REMOTE" --tags --prune

ORIGIN_MAIN="$ORIGIN_REMOTE/main"
ORIGIN_MAIN_VENTI="$ORIGIN_REMOTE/main-venti"
UPSTREAM_MAIN="$UPSTREAM_REMOTE/main"

for ref in "$ORIGIN_MAIN" "$ORIGIN_MAIN_VENTI" "$UPSTREAM_MAIN"; do
    if ! git -C "$REPO_ROOT" rev-parse --verify --quiet "$ref" >/dev/null; then
        echo "Error: required ref '$ref' was not found." >&2
        exit 1
    fi
done

if ! git -C "$REPO_ROOT" merge-base --is-ancestor "$ORIGIN_MAIN" "$UPSTREAM_MAIN"; then
    echo "Error: '$ORIGIN_MAIN' is not an ancestor of '$UPSTREAM_MAIN'." >&2
    echo "Refusing to force-push 'main'; reconcile '$ORIGIN_MAIN' manually before syncing." >&2
    exit 1
fi

MAIN_BEHIND_COUNT="$(git -C "$REPO_ROOT" rev-list --count "$ORIGIN_MAIN..$UPSTREAM_MAIN")"
VENTI_BEHIND_COUNT="$(git -C "$REPO_ROOT" rev-list --count "$ORIGIN_MAIN_VENTI..$UPSTREAM_MAIN")"
UPSTREAM_SHA="$(git -C "$REPO_ROOT" rev-parse "$UPSTREAM_MAIN")"
UPSTREAM_SHORT="$(git -C "$REPO_ROOT" rev-parse --short "$UPSTREAM_MAIN")"
MAIN_VENTI_SHA="$(git -C "$REPO_ROOT" rev-parse "$ORIGIN_MAIN_VENTI")"

INCOMING_TAGS="$(git -C "$REPO_ROOT" tag --merged "$UPSTREAM_MAIN" --no-merged "$ORIGIN_MAIN_VENTI" --sort=-v:refname || true)"
INCOMING_COMMITS="$(git -C "$REPO_ROOT" log --oneline "$ORIGIN_MAIN_VENTI..$UPSTREAM_MAIN" || true)"
FORK_COMMITS="$(git -C "$REPO_ROOT" log --oneline --no-merges "$UPSTREAM_MAIN..$ORIGIN_MAIN_VENTI" || true)"

echo ""
echo "=== Upstream Sync Summary ==="
echo "Upstream head:           $UPSTREAM_MAIN ($UPSTREAM_SHORT / $UPSTREAM_SHA)"
echo "Fork main-venti head:    $ORIGIN_MAIN_VENTI ($MAIN_VENTI_SHA)"
echo "main behind upstream:    $MAIN_BEHIND_COUNT commit(s)"
echo "main-venti behind:       $VENTI_BEHIND_COUNT commit(s)"
echo ""

if [[ -n "$INCOMING_TAGS" ]]; then
    echo "Incoming upstream release tags:"
    while IFS= read -r tag; do
        [[ -n "$tag" ]] && echo "  - $tag"
    done <<< "$INCOMING_TAGS"
    echo ""
fi

if [[ -n "$INCOMING_COMMITS" ]]; then
    echo "Incoming upstream commits ($ORIGIN_MAIN_VENTI..$UPSTREAM_MAIN):"
    echo "$INCOMING_COMMITS"
    echo ""
fi

if [[ -n "$FORK_COMMITS" ]]; then
    echo "Current fork-only commits on $ORIGIN_MAIN_VENTI (check if any were absorbed upstream):"
    echo "$FORK_COMMITS"
    echo ""
fi

if [[ "$DRY_RUN" -eq 1 ]]; then
    echo "[dry-run] No branches pushed or PRs opened."
    exit 0
fi

# Step 1: Fast-forward main on origin (and local branch if it exists and is not checked out elsewhere).
if [[ "$MAIN_BEHIND_COUNT" -gt 0 ]]; then
    echo "Fast-forwarding '$ORIGIN_REMOTE/main' by $MAIN_BEHIND_COUNT commit(s)..."
    git -C "$REPO_ROOT" push "$ORIGIN_REMOTE" "$UPSTREAM_SHA:refs/heads/main"
    if git -C "$REPO_ROOT" show-ref --verify --quiet refs/heads/main; then
        MAIN_WORKTREE="$(git -C "$REPO_ROOT" worktree list --porcelain | awk '/^worktree /{wt=$2} /^branch refs\/heads\/main$/{print wt}')"
        if [[ -z "$MAIN_WORKTREE" ]]; then
            git -C "$REPO_ROOT" branch -f main "$UPSTREAM_SHA"
        else
            git -C "$MAIN_WORKTREE" merge --ff-only "$UPSTREAM_SHA" || true
        fi
    fi
else
    echo "'$ORIGIN_REMOTE/main' is already identical to '$UPSTREAM_MAIN'."
fi

# Step 2: Check whether main-venti needs a merge PR.
if [[ "$VENTI_BEHIND_COUNT" -eq 0 ]]; then
    echo "'$ORIGIN_MAIN_VENTI' is already up to date with '$UPSTREAM_MAIN'. No sync PR needed."
    exit 0
fi

SYNC_BRANCH="sync/upstream-$UPSTREAM_SHORT"
if [[ -n "$CUSTOM_WORKTREE" ]]; then
    WORKTREE_DIR="$CUSTOM_WORKTREE"
    CREATED_TEMP_WORKTREE=0
else
    WORKTREE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/hex1b-sync-${UPSTREAM_SHORT}-XXXXXX")"
    rmdir "$WORKTREE_DIR"
    CREATED_TEMP_WORKTREE=1
fi

KEEP_WORKTREE=0
cleanup() {
    if [[ "$KEEP_WORKTREE" -eq 0 && -d "$WORKTREE_DIR" ]]; then
        git -C "$REPO_ROOT" worktree remove --force "$WORKTREE_DIR" >/dev/null 2>&1 || true
        git -C "$REPO_ROOT" worktree prune >/dev/null 2>&1 || true
    fi
}
trap cleanup EXIT

if git -C "$REPO_ROOT" show-ref --verify --quiet "refs/heads/$SYNC_BRANCH"; then
    EXISTING_BRANCH_WT="$(git -C "$REPO_ROOT" worktree list --porcelain | awk -v b="refs/heads/$SYNC_BRANCH" '/^worktree /{wt=$2} $0=="branch "b{print wt}')"
    if [[ -n "$EXISTING_BRANCH_WT" ]]; then
        echo "Error: branch '$SYNC_BRANCH' is already checked out at '$EXISTING_BRANCH_WT'." >&2
        KEEP_WORKTREE=1
        exit 1
    fi
    git -C "$REPO_ROOT" worktree add -B "$SYNC_BRANCH" "$WORKTREE_DIR" "$ORIGIN_MAIN_VENTI"
else
    git -C "$REPO_ROOT" worktree add -b "$SYNC_BRANCH" "$WORKTREE_DIR" "$ORIGIN_MAIN_VENTI"
fi

echo "Merging '$UPSTREAM_MAIN' into '$SYNC_BRANCH' at '$WORKTREE_DIR'..."
set +e
git -C "$WORKTREE_DIR" merge --no-ff --no-edit "$UPSTREAM_MAIN"
MERGE_EXIT=$?
set -e

if [[ "$MERGE_EXIT" -ne 0 ]]; then
    KEEP_WORKTREE=1
    echo "" >&2
    echo "Merge conflict while merging '$UPSTREAM_MAIN' into '$SYNC_BRANCH'." >&2
    echo "Conflicted files:" >&2
    git -C "$WORKTREE_DIR" diff --name-only --diff-filter=U >&2
    echo "" >&2
    echo "Worktree preserved at: $WORKTREE_DIR" >&2
    echo "Resolve conflicts, review whether any fork fix can now be dropped, then run:" >&2
    echo "  git -C \"$WORKTREE_DIR\" commit" >&2
    echo "  git -C \"$WORKTREE_DIR\" push -u \"$ORIGIN_REMOTE\" \"$SYNC_BRANCH\"" >&2
    echo "  gh pr create --repo \"$REPO\" --base main-venti --head \"$SYNC_BRANCH\" --title \"Sync upstream mitchdenny/hex1b ($UPSTREAM_SHORT)\"" >&2
    exit 2
fi

echo "Pushing '$SYNC_BRANCH' to '$ORIGIN_REMOTE'..."
git -C "$WORKTREE_DIR" push -u "$ORIGIN_REMOTE" "$SYNC_BRANCH"

PR_BODY_FILE="$(mktemp "${TMPDIR:-/tmp}/hex1b-sync-pr-XXXXXX.md")"
{
    echo "Syncs \`mitchdenny/hex1b@main\` (\`$UPSTREAM_SHORT\`, +$VENTI_BEHIND_COUNT commit(s)) into \`main-venti\` via merge commit so fork history stays intact."
    echo ""
    echo "## Upstream Release Tags"
    if [[ -n "$INCOMING_TAGS" ]]; then
        while IFS= read -r tag; do
            [[ -n "$tag" ]] && echo "- \`$tag\`"
        done <<< "$INCOMING_TAGS"
    else
        echo "- None"
    fi
    echo ""
    echo "## Incoming Upstream Commits (\`$MAIN_VENTI_SHA\`..\`$UPSTREAM_SHORT\`)"
    echo '```'
    echo "$INCOMING_COMMITS"
    echo '```'
    echo ""
    echo "## Fork-Only Commits on \`main-venti\` (Review for Upstream Absorption)"
    if [[ -n "$FORK_COMMITS" ]]; then
        echo '```'
        echo "$FORK_COMMITS"
        echo '```'
    else
        echo "_None_"
    fi
    echo ""
    echo "## Checklist"
    echo "- [ ] Venti CI checks (\`ubuntu-latest\`, \`macos-15\`, \`windows-latest\`) pass"
    echo "- [ ] Check whether any fork patch listed above is now upstream and can be dropped"
    echo "- [ ] Merge into \`main-venti\` (do not squash-rewrite \`main-venti\` history against \`main\` if avoiding future conflicts, or use standard merge commit)"
    echo "- [ ] Bump \`external/hex1b\` submodule pointer in \`ChilliCream/venti\`"
} > "$PR_BODY_FILE"

PR_TITLE="Sync upstream mitchdenny/hex1b ($UPSTREAM_SHORT)"
EXISTING_PR="$(gh pr list --repo "$REPO" --head "$SYNC_BRANCH" --base main-venti --state open --json url --jq '.[0].url' || true)"

if [[ -n "$EXISTING_PR" ]]; then
    echo "Updating existing PR: $EXISTING_PR"
    gh pr edit "$EXISTING_PR" --repo "$REPO" --title "$PR_TITLE" --body-file "$PR_BODY_FILE"
    rm -f "$PR_BODY_FILE"
else
    echo "Opening PR against '$REPO:main-venti'..."
    gh pr create --repo "$REPO" --base main-venti --head "$SYNC_BRANCH" --title "$PR_TITLE" --body-file "$PR_BODY_FILE"
    rm -f "$PR_BODY_FILE"
fi
