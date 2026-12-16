#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../lib.sh"
setup

[[ "${CONFORMANCE_SIGNED_IN:-0}" == 1 ]] || fail "Run with --signed-in mixed"
run_pipeline_live "$TEST_DIR/pipeline.dot"
assert_exit_code 0 "$PIPELINE_EXIT"
assert_node_outcome "$LOGS_DIR" codex success
assert_node_outcome "$LOGS_DIR" claude success
assert_signed_in_provider codex openai gpt-6-astra
assert_signed_in_provider claude anthropic claude-sonnet-5-5
assert_contains "$(cat "$LOGS_DIR/codex/response.md")" "CODEX_SIGN_IN_OK" "Codex returned its sentinel"
assert_contains "$(cat "$LOGS_DIR/claude/response.md")" "CLAUDE_SIGN_IN_OK" "Claude returned its sentinel"
pass "Codex and Claude completed stages in the same pipeline"
