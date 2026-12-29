#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../../lib.sh"
setup
echo "turn cap fixture" > "$LOGS_DIR/pipeline-input.txt"
run_pipeline_live "$TEST_DIR/pipeline.dot"
[[ "$PIPELINE_EXIT" != 0 ]]
assert_contains "$(jq -r .failure_reason "$LOGS_DIR/capped/status.json")" "max_turns"
pass "Claude enforced the one-turn limit"
