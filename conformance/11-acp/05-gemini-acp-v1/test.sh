#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../lib.sh"
setup

export GEMINI_API_KEY=fixture GOOGLE_API_KEY=fixture
export ATTRACTOR_GEMINI_ACP_AGENT_BIN="$TEST_DIR/mock.py"
run_pipeline "$TEST_DIR/pipeline.dot"
assert_exit_code 0 "$PIPELINE_EXIT"
assert_node_outcome "$LOGS_DIR" agent success
assert_contains "$(cat "$LOGS_DIR/agent/response.md")" "ACP works"
pass "ACP v1 allocates a session, handles a permission request and collects streamed text"
