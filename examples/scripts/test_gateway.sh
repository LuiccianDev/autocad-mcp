#!/usr/bin/env bash
# Self-contained Bash / cURL diagnostic script for AutoCAD AI Gateway.
# Reads AUTOCAD_GATEWAY_TOKEN from the environment (never hardcoded) and passes
# it to curl via stdin (--config -) so it is not exposed in process listings.

set -euo pipefail

GATEWAY_URL="${GATEWAY_URL:-http://127.0.0.1:5055}"
GATEWAY_URL="${GATEWAY_URL%/}"
TEST_EXECUTE=0

if [[ "${1:-}" == "--test-execute" ]]; then
    TEST_EXECUTE=1
elif [[ $# -gt 0 ]]; then
    echo "Usage: $0 [--test-execute]" >&2
    exit 2
fi

if [[ ! "$GATEWAY_URL" =~ ^https?://(127\.0\.0\.1|localhost)(:[0-9]+)?$ ]]; then
    echo "ERROR: GATEWAY_URL must be an absolute loopback URL (http://127.0.0.1:<port> or http://localhost:<port>)." >&2
    exit 1
fi

if [[ -z "${AUTOCAD_GATEWAY_TOKEN:-}" ]]; then
    echo "ERROR: AUTOCAD_GATEWAY_TOKEN is not set. Export the active session token from your Gateway descriptor before running this script." >&2
    exit 1
fi

TOKEN="$AUTOCAD_GATEWAY_TOKEN"
# Escape backslashes and double quotes for curl --config syntax.
ESCAPED_TOKEN="${TOKEN//\\/\\\\}"
ESCAPED_TOKEN="${ESCAPED_TOKEN//\"/\\\"}"

if [[ ${#TOKEN} -le 12 ]]; then
    MASKED_TOKEN="***"
else
    MASKED_TOKEN="${TOKEN:0:8}...${TOKEN: -4}"
fi

echo "================================================="
echo "  AutoCAD AI Gateway Diagnostics"
echo "================================================="
echo "Target URL : $GATEWAY_URL"
echo "Token      : $MASKED_TOKEN"
echo ""

curl_gateway() {
    local method="$1"
    local path="$2"
    local body="${3:-}"
    local config
    config=$(printf 'header = "X-Gateway-Token: %s"\n' "$ESCAPED_TOKEN")
    if [[ "$method" == "POST" ]]; then
        printf '%s\n' "$config" | curl -sS --noproxy '*' --max-time 5 -w "\n%{http_code}" \
            --config - \
            -X POST \
            -H "Content-Type: application/json" \
            -d "$body" \
            "${GATEWAY_URL}${path}"
    else
        printf '%s\n' "$config" | curl -sS --noproxy '*' --max-time 5 -w "\n%{http_code}" \
            --config - \
            "${GATEWAY_URL}${path}"
    fi
}

echo -n "[1/2] Checking Gateway health (/_ping)... "
PING_RESPONSE="$(curl_gateway GET /_ping)"
PING_BODY="$(printf '%s\n' "$PING_RESPONSE" | sed '$d')"
PING_STATUS="$(printf '%s\n' "$PING_RESPONSE" | tail -n 1)"

if [[ "$PING_STATUS" -eq 200 ]]; then
    echo "[OK]"
    echo "Response: $PING_BODY"
else
    echo "[FAILED] (HTTP $PING_STATUS)"
    echo "Verify AutoCAD 2027 is open and AI_START_SERVER is running." >&2
    exit 1
fi

echo -n "[2/2] Querying active drawing (/context/info)... "
DRAWING_RESPONSE="$(curl_gateway GET /context/info)"
DRAWING_BODY="$(printf '%s\n' "$DRAWING_RESPONSE" | sed '$d')"
DRAWING_STATUS="$(printf '%s\n' "$DRAWING_RESPONSE" | tail -n 1)"

if [[ "$DRAWING_STATUS" -eq 200 ]]; then
    echo "[OK]"
    echo "Response: $DRAWING_BODY"
else
    echo "[FAILED] (HTTP $DRAWING_STATUS)"
    exit 1
fi

if [[ "$TEST_EXECUTE" -eq 1 ]]; then
    echo -n "[OPT] Testing command injection (/execute)... "
    EXEC_RESPONSE="$(curl_gateway POST /execute '{"command": "_.ZOOM\nE\n"}')"
    EXEC_BODY="$(printf '%s\n' "$EXEC_RESPONSE" | sed '$d')"
    EXEC_STATUS="$(printf '%s\n' "$EXEC_RESPONSE" | tail -n 1)"
    if [[ "$EXEC_STATUS" -eq 200 ]]; then
        echo "[OK]"
        echo "Response: $EXEC_BODY"
    else
        echo "[BLOCKED/ERROR] (HTTP $EXEC_STATUS)"
        echo "Note: /execute returns 403 restricted_mode when Restricted Mode is enabled (default)."
    fi
fi

echo ""
echo "Gateway is active, authenticated, and responding properly."
