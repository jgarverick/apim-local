#!/usr/bin/env bash
# Tags the commit in SHA if the pull request that merged as it has a release label, and starts the
# Release workflow for the tag. tag-release.yml runs this. DRY_RUN=1 prints the version and stops.
set -euo pipefail

: "${SHA:?}" "${GITHUB_REPOSITORY:?}"

labels=$(gh api "repos/$GITHUB_REPOSITORY/commits/$SHA/pulls" \
  --jq ".[] | select(.merged_at != null and .merge_commit_sha == \"$SHA\") | .labels[].name | select(startswith(\"release: \"))")
case "$labels" in
  "") echo "No release label on this merge, so there's nothing to tag."; exit 0 ;;
  "release: major" | "release: minor" | "release: patch") bump=${labels#release: } ;;
  *) echo "::error::Use one of release: major, release: minor, or release: patch. Found: ${labels//$'\n'/, }"; exit 1 ;;
esac

# A re-run of CI must not release the same commit twice. If the earlier run made the tag but couldn't
# start the release, start it from the Actions tab.
existing=$(git tag --points-at "$SHA" | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | head -1 || true)
if [ -n "$existing" ]; then
  echo "::notice::$existing already points at this commit."
  exit 0
fi

latest=$(git tag --list 'v*' --sort=-v:refname | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | head -1 || true)
if [ -n "$latest" ] && ! git merge-base --is-ancestor "$latest" "$SHA"; then
  # CI finished on a later merge first, and that release already has this commit.
  echo "::notice::$latest is on a later commit, so this merge is already released."
  exit 0
fi
IFS=. read -r major minor patch <<< "${latest:-v0.0.0}"
major=${major#v}
case "$bump" in
  major) next="v$((major + 1)).0.0" ;;
  minor) next="v$major.$((minor + 1)).0" ;;
  patch) next="v$major.$minor.$((patch + 1))" ;;
esac

echo "::notice::$bump release: ${latest:-no tag yet} to $next at $SHA."
[ "${DRY_RUN:-}" = 1 ] && exit 0

git -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" \
  tag -a "$next" "$SHA" -m "$next"
git push origin "refs/tags/$next"
gh workflow run release.yml --repo "$GITHUB_REPOSITORY" --ref "$next" -f publish=true
