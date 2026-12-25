#!/usr/bin/env bash
#
# post-signed-inbox.sh — sign ONE body, POST it to a webhook inbox (`…/api/hooks/<target>`), and ask again,
# bounded, while the answer is "not now". The ONE transport of core CD's own deliveries: the closure record and
# the build fact (main-cd.yml) and the control hand-over (post-self-update-announcement.sh). It decides nothing
# about the answer: the caller reads the code and the body, because each delivery has its own remedies.
#
# Environment (never argv — the secret must not land in `ps` output):
#   URL            the inbox, https only
#   BODY_FILE      the file whose bytes are signed and sent
#   SECRET         the HMAC the inbox verifies X-Hub-Signature-256 against
#   RESP           where the last answer's body is written
#   CODE_FILE      where the last answer's HTTP code is written; 000 = no complete, verified answer
#   RETRY_SECONDS  the waits between attempts, e.g. "15 30 60"; one attempt more than there are waits
#
# Exits 0 once a code is written — a refusal included. Exits 1 only on an input it cannot work with.
#
# 🚨 A "NOT NOW" IS ASKED AGAIN, A REFUSAL NEVER (MeshWeaver#10174). The inbox answers 503 while the instance's store
# is busy, and that write may still land; 502 and 504 are the gateway's during a roll. A repeat can therefore be a
# SECOND delivery of the same bytes, so a caller uses this only for a receiver that tolerates one.
# 🚨 THE ANSWER IS THE BODY, NOT THE END OF THE CONNECTION (MeshWeaver#10052, #10029, #10055). Twice the inbox sent its
# whole `accepted, verified` answer and the connection then stayed open until curl's 60 s limit. A complete answer
# counts however the transfer ended — if it is whole and VERIFIED. Anything else on a failed transfer is 000.
set -euo pipefail

for v in URL BODY_FILE SECRET RESP CODE_FILE RETRY_SECONDS; do
  [ -n "${!v:-}" ] || { echo "::error::post-signed-inbox: \$$v is empty — refusing to sign or send anything"; exit 1; }
done
case "$URL" in
  https://*/api/hooks/?*) ;;
  *) echo "::error::post-signed-inbox: the URL is not an https URL of a webhook inbox — refusing to sign anything to it"; exit 1 ;;
esac
[ -s "$BODY_FILE" ] || { echo "::error::post-signed-inbox: the body file is empty — nothing to deliver"; exit 1; }
[[ "$RETRY_SECONDS" =~ ^[0-9]+(\ [0-9]+)*$ ]] \
  || { echo "::error::post-signed-inbox: RETRY_SECONDS '$RETRY_SECONDS' is not a list of whole seconds"; exit 1; }
read -ra waits <<< "$RETRY_SECONDS"
tries=$(( ${#waits[@]} + 1 ))
# The HMAC is keyed from the ENVIRONMENT inside python3, never `openssl -hmac "$SECRET"`: an argv is readable by
# every process on the runner (/proc/<pid>/cmdline) for the life of the call (review on MeshWeaver#8372).
SIG=$(BODY_FILE="$BODY_FILE" SECRET="$SECRET" python3 -c 'import hashlib, hmac, os; print("sha256=" + hmac.new(os.environ["SECRET"].encode(), open(os.environ["BODY_FILE"], "rb").read(), hashlib.sha256).hexdigest())')
# The job's GitHub OIDC token for the incoming gate (gate-oidc.py), from a 0600 FILE — never an argv. Empty when
# the URL is not behind the gate or the job cannot mint one; the HMAC above stays the receiver's own check.
gate_hdr="${RUNNER_TEMP:-/tmp}/inbox-gate-$$"
trap 'rm -f "$gate_hdr"' EXIT
for try in $(seq 1 "$tries"); do
  : > "$RESP"   # never read an earlier attempt's answer
  python3 "$(dirname "$0")/gate-oidc.py" header-file "$URL" "$gate_hdr"   # per POST: a token lives minutes
  curl_rc=0
  code=$(curl -sS -o "$RESP" -w '%{http_code}' --connect-timeout 10 --max-time 60 \
    -X POST "$URL" -H 'Content-Type: application/json' \
    -H "X-Hub-Signature-256: $SIG" -H "@$gate_hdr" --data-binary "@$BODY_FILE") || curl_rc=$?
  echo "POST $URL -> ${code:-000} (curl $curl_rc, attempt $try of $tries): $(cat "$RESP")"
  if [ "$curl_rc" != 0 ]; then
    if [ "${code:0:1}" = 2 ] && python3 -c 'import json, sys; sys.exit(json.load(open(sys.argv[1])).get("signature") != "verified")' "$RESP" 2>/dev/null; then
      echo "::warning::the inbox answered in full, but its connection did not end cleanly (curl $curl_rc) — reading the answer it gave"
    else
      code=000
    fi
  fi
  case "$code" in 000|502|503|504) ;; *) break ;; esac
  [ "$try" = "$tries" ] || sleep "${waits[$((try - 1))]}"
done
printf '%s' "$code" > "$CODE_FILE"
