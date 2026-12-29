#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../../lib.sh"
setup
run_pipeline_live "$TEST_DIR/pipeline.dot"
assert_exit_code 0 "$PIPELINE_EXIT"
assert_signed_in_provider next openai gpt-6-astra
first=$(jq -er '.context_updates["llm.openai.thread.shared"]' "$LOGS_DIR/first/status.json")
next=$(jq -er '.context_updates["llm.openai.thread.shared"]' "$LOGS_DIR/next/status.json")
[[ "$first" == "$next" && "$(cat "$LOGS_DIR/first/response.md")" == READY && "$(cat "$LOGS_DIR/next/response.md")" == 714928 ]]
pass "Recovered the secret on the same openai thread"
