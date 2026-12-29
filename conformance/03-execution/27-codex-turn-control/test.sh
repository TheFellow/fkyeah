#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../lib.sh"
setup
export PATH="$TEST_DIR:$PATH"
unset OPENAI_API_KEY CODEX_API_KEY CODEX_ACCESS_TOKEN OPENAI_BASE_URL OPENAI_API_BASE CODEX_BASE_URL CHATGPT_BASE_URL OPENAI_IDENTITY_TOKEN_FILE OPENAI_FEDERATED_CREDENTIAL_ID
cd "$LOGS_DIR"
python3 "$TEST_DIR/control.py" "$ATTRACTOR_BIN"
pass "Steering, interruption, and one-time approvals reached the active Codex turn"
