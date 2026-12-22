#!/usr/bin/env bash
# prime-storage-token.sh — take the storage token WHILE the azure/login assertion is still valid.
#
#   prime-storage-token.sh "<account>/<share>[/<base>] …"      (the vars.BAKE_PUBLISH_TARGETS form)
#
# 🚨 WHY. `azure/login` hands the CLI a GitHub OIDC assertion that Entra accepts for about ten
# minutes. The CLI exchanges it once per RESOURCE, at the first call that needs that resource. A job
# that signs in, works for longer than that and only then reads the share asks for its FIRST storage
# token with an expired assertion, and every read fails for the rest of the job. Measured on the
# combo verification's largest slot, 2026-12-22: the 21 runs that reached the read less than 9 min
# 40 s after the login read every publication; the 5 that reached it after 9 min 55 s or more read
# none, and verified nothing. Once taken, the token is cached for the job (about an hour) and later
# `az` processes use it.
#
# Only the FIRST target is asked, the one the combo lander reads. The token is for the storage
# resource, not for one account, so it serves every other target too.
#
# Of that target only <account> and <share> are used. A <base> is accepted, because the variable may
# carry one, and IGNORED: the call always asks whether `prebuilt-bundles` exists at the root of the
# share. "false" takes the token just as well as "true", so this is no check that the publication is there.
#
# One real data-plane read, so the token is taken for exactly the scope the later reads ask for.
# It never fails the job: whether the share CAN be read is decided by the reader that needs it,
# which refuses. This only says early, with the reason, that it will not be.
set -uo pipefail
target="${1:-}"; target="${target%% *}"
if [ -z "$target" ]; then
  echo "::notice::no publish target was given, so no storage token was taken."; exit 0
fi
account="${target%%/*}"; rest="${target#*/}"; share="${rest%%/*}"
err="$(mktemp)"; trap 'rm -f "$err"' EXIT
attempt=0
while :; do
  if answer=$(az storage directory exists --account-name "$account" --share-name "$share" \
      --name prebuilt-bundles --auth-mode login --backup-intent --query exists -o tsv \
      --only-show-errors 2>"$err") && [ -n "$answer" ]; then
    echo "storage token: taken (attempt $((attempt + 1)))"; exit 0
  fi
  attempt=$((attempt + 1))
  # shellcheck disable=SC2086 # the delays are a word list
  delay=$(printf '%s\n' ${SHARE_READ_DELAYS-5 15} | sed -n "${attempt}p")
  [ -n "$delay" ] || break
  echo "storage token: attempt $attempt failed ($(tr '\n\r' '  ' < "$err" | cut -c1-400)); retrying in ${delay}s" >&2
  sleep "$delay"
done
echo "::warning title=No storage token::the publication share could not be read right after the login ($attempt attempts): $(tr '\n\r' '  ' < "$err" | cut -c1-400). A later read of a sealed publication will refuse unless the share answers by then."
