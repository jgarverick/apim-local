#!/usr/bin/env bash
# Tags the commit in SHA if a pull request merged since the latest release has a release label, and
# starts the Release workflow for the tag. tag-release.yml runs this. DRY_RUN=1 prints the version and
# stops.
set -euo pipefail

: "${SHA:?}" "${GITHUB_REPOSITORY:?}"

latest=$(git tag --list 'v*' --sort=-v:refname | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | head -1 || true)
if [ -n "$latest" ] && git merge-base --is-ancestor "$SHA" "$latest"; then
  # CI ran again, or finished on a later merge first. If the tag exists but its release didn't start,
  # start release.yml from the Actions tab.
  echo "::notice::$latest already includes this commit."
  exit 0
fi

# Take the largest label since the latest release, not only this merge's. An earlier merge whose CI
# failed, or hasn't finished, ships in this release too, so its label counts.
bump=0
for commit in $(git rev-list --first-parent "${latest:+$latest..}$SHA"); do
  labels=$(gh api "repos/$GITHUB_REPOSITORY/commits/$commit/pulls" \
    --jq ".[] | select(.merged_at != null and .merge_commit_sha == \"$commit\") | .labels[].name | select(startswith(\"release: \"))")
  while IFS= read -r label; do
    case "$label" in
      "") size=0 ;;
      "release: patch") size=1 ;;
      "release: minor") size=2 ;;
      "release: major") size=3 ;;
      *) echo "::error::Use release: major, release: minor, or release: patch. Found $label on $commit."; exit 1 ;;
    esac
    if [ "$size" -gt "$bump" ]; then bump=$size; fi
  done <<< "$labels"
done

IFS=. read -r major minor patch <<< "${latest:-v0.0.0}"
major=${major#v}
case "$bump" in
  0) echo "No merge since ${latest:-the start} has a release label, so there's nothing to tag."; exit 0 ;;
  1) next="v$major.$minor.$((patch + 1))" ;;
  2) next="v$major.$((minor + 1)).0" ;;
  3) next="v$((major + 1)).0.0" ;;
esac

echo "::notice::Tagging $SHA as $next, after ${latest:-no earlier tag}."
if [ "${DRY_RUN:-}" = 1 ]; then exit 0; fi

git -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" \
  tag -a "$next" "$SHA" -m "$next"
git push origin "refs/tags/$next"
gh workflow run release.yml --repo "$GITHUB_REPOSITORY" --ref "$next" -f publish=true
