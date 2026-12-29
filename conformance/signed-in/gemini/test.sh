#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../lib.sh"
setup
run_pipeline_live "$TEST_DIR/pipeline.dot"
assert_exit_code 0 "$PIPELINE_EXIT"
assert_node_outcome "$LOGS_DIR" agent success
assert_json_field "$LOGS_DIR/agent/status.json" '.context_updates["llm.model"]' gemini-helium
assert_json_field "$LOGS_DIR/agent/status.json" '.context_updates["llm.reasoning_effort"]' low
[[ "$(cat "$LOGS_DIR/google-check.txt")" == ANTIGRAVITY_OK ]]
assert_contains "$(cat "$LOGS_DIR/agent/response.md")" ANTIGRAVITY_OK
pass "Antigravity selected model and effort and created the workspace artifact"
