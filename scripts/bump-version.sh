#!/usr/bin/env bash
# Changes the version in the VERSION file, the only place that holds it.
#
#   scripts/bump-version.sh [patch | minor | major | X.Y.Z] [--dry-run]
#
# The Windows projects (apps/windows/Directory.Build.props), both package scripts and the release workflow read it from
# there, so nothing else has to change.
set -euo pipefail

VERSION_FILE="$(cd "$(dirname "$0")/.." && pwd)/VERSION"
BUMP="patch"
DRY_RUN=0

for arg in "$@"; do
    case "$arg" in
        --dry-run|-n) DRY_RUN=1 ;;
        patch|minor|major) BUMP="$arg" ;;
        *)
            if [[ ! "$arg" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
                echo "Usage: scripts/bump-version.sh [patch|minor|major|X.Y.Z] [--dry-run]" >&2
                exit 1
            fi
            BUMP="$arg"
            ;;
    esac
done

CURRENT="$(tr -d '[:space:]' < "$VERSION_FILE")"
if [[ ! "$CURRENT" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    echo "Invalid version in $VERSION_FILE: '$CURRENT' (expected X.Y.Z)." >&2
    exit 1
fi
MAJOR="${BASH_REMATCH[1]}" MINOR="${BASH_REMATCH[2]}" PATCH="${BASH_REMATCH[3]}"

case "$BUMP" in
    patch) NEXT="$MAJOR.$MINOR.$((PATCH + 1))" ;;
    minor) NEXT="$MAJOR.$((MINOR + 1)).0" ;;
    major) NEXT="$((MAJOR + 1)).0.0" ;;
    *) NEXT="$BUMP" ;;
esac

if [ "$DRY_RUN" = "1" ]; then
    echo "[dry-run] VERSION: $CURRENT -> $NEXT"
    exit 0
fi
printf '%s\n' "$NEXT" > "$VERSION_FILE"
echo "VERSION: $CURRENT -> $NEXT"
