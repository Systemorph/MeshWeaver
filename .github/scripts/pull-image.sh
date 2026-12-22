#!/usr/bin/env bash
# Bounded transport retry for a `docker pull` from ACR — the image half of acr-login.sh, same idiom
# (5 attempts, 5s→40s exponential backoff, a fresh `az acr login` per attempt, red after the last).
#
#   pull-image.sh <image reference> [<platform>]
#
# Why this exists: `docker run <image>` pulls IMPLICITLY, once, inside the command whose exit code is
# the verdict. Main-cd run 51154156717 (#9944): the compatibility ladder's `docker run` got
# `failed to fetch oauth token … EOF` from the registry, exited 125 having linked nothing, and the
# promoted set was refused for the fleet as if its modules did not link. Pull HERE, then
# `docker run --pull never`: a registry blip is retried, and it can never be read as a verdict.
set -uo pipefail
image="${1:?usage: pull-image.sh <image reference> [<platform>]}"
platform="${2:-linux/amd64}"
attempts=5
for attempt in $(seq 1 "$attempts"); do
  if az acr login --name meshweaver && docker pull --quiet --platform "$platform" "$image"; then
    [ "$attempt" -gt 1 ] && echo "pull-image: pulled $image on attempt $attempt"
    exit 0
  fi
  if [ "$attempt" -lt "$attempts" ]; then
    delay=$((5 * 2 ** (attempt - 1)))
    echo "pull-image: attempt $attempt failed for $image; retrying in ${delay}s" >&2
    sleep "$delay"
  fi
done
echo "::error::could not pull $image after $attempts attempts — a REGISTRY/transport failure, not a verdict on the image: nothing ran in it. Re-run this job."
exit 1
