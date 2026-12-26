#!/usr/bin/env bash
# The image with this name in eng/images/Dockerfile: docker run --rm "$(eng/image.sh gitleaks)" …
set -euo pipefail
awk -v name="$1" '$1 == "FROM" && $4 == name { print $2; found = 1 } END { exit !found }' "$(dirname "$0")/images/Dockerfile" \
  || { echo "eng/images/Dockerfile has no image '$1'" >&2; exit 1; }
