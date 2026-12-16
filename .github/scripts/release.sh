#!/bin/bash
# Adds the given files to a GitHub release. A version tag (v0.2.0) gets its
# own release; the main branch updates the "latest" pre-release. The Mac and
# Windows workflows both call this, each adding its own downloads.
set -euo pipefail

if [ "${GITHUB_REF_TYPE:-}" = "tag" ]; then
  tag="$GITHUB_REF_NAME"
  title="Undertone $GITHUB_REF_NAME"
  flags=()
else
  tag="latest"
  title="Latest build"
  flags=(--prerelease)
fi

if ! gh release view "$tag" >/dev/null 2>&1; then
  gh release create "$tag" "${flags[@]}" --target "$GITHUB_SHA" --title "$title" \
    --notes "Downloads for Mac and Windows. See the README for how to install. Built from the main branch." \
    || true   # the other workflow may have just created it
fi
gh release upload "$tag" "$@" --clobber
