#!/usr/bin/env bash
# conformance/run-all.sh — Test runner for attractor conformance suite
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TIMEOUT="${CONFORMANCE_TIMEOUT:-30}"
CODING_AGENT_TIMEOUT="${CONFORMANCE_TIMEOUT_CODING_AGENT:-180}"
SIGNED_IN_TIMEOUT="${CONFORMANCE_TIMEOUT_SIGNED_IN:-300}"

# ── Colors ──────────────────────────────────────────────────────────
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[0;33m'
BOLD='\033[1m'
NC='\033[0m'

# ── Counters ────────────────────────────────────────────────────────
TOTAL=0
PASSED=0
FAILED=0
SKIPPED=0
FAILED_TESTS=()

# ── Discover tests ──────────────────────────────────────────────────
discover_tests() {
    local filter="${1:-}"

    if [[ -n "$filter" ]]; then
        # Filter can be "01-parsing" (category) or "03-execution/04-tool-success" (single test)
        if [[ -f "$SCRIPT_DIR/$filter/test.sh" ]]; then
            echo "$SCRIPT_DIR/$filter/test.sh"
        elif [[ -d "$SCRIPT_DIR/$filter" ]]; then
            find "$SCRIPT_DIR/$filter" -name "test.sh" -type f | sort
        else
            echo "Error: no tests match filter '$filter'" >&2
            exit 1
        fi
    else
        find "$SCRIPT_DIR" -path "*/[0-9][0-9]-*/test.sh" -type f | sort
    fi
}

# ── Run a single test ───────────────────────────────────────────────
run_test() {
    local test_script="$1"
    local test_dir
    test_dir="$(dirname "$test_script")"
    local test_name
    test_name="${test_dir#"$SCRIPT_DIR"/}"
    local effective_timeout="$TIMEOUT"
    if [[ "${CONFORMANCE_SIGNED_IN:-0}" == 1 ]]; then
        effective_timeout="$SIGNED_IN_TIMEOUT"
    elif [[ "$test_name" == 08-coding-agent/* ]]; then
        effective_timeout="$CODING_AGENT_TIMEOUT"
    fi

    TOTAL=$((TOTAL + 1))

    local exit_code=0
    local output=""

    # Run with timeout
    output="$(cd "$test_dir" && timeout "$effective_timeout" bash test.sh 2>&1)" || exit_code=$?
    if [[ "$exit_code" == 77 && "${CONFORMANCE_SIGNED_IN:-0}" == 1 ]]; then
        output="Signed-in conformance requires a pass. $output"
        exit_code=1
    fi

    if [[ $exit_code -eq 0 ]]; then
        PASSED=$((PASSED + 1))
        echo -e "  ${GREEN}PASS${NC}  $test_name"
    elif [[ $exit_code -eq 77 ]]; then
        SKIPPED=$((SKIPPED + 1))
        echo -e "  ${YELLOW}SKIP${NC}  $test_name"
    elif [[ $exit_code -eq 124 ]]; then
        FAILED=$((FAILED + 1))
        FAILED_TESTS+=("$test_name (TIMEOUT)")
        echo -e "  ${RED}FAIL${NC}  $test_name  ${RED}(timeout after ${effective_timeout}s)${NC}"
    else
        FAILED=$((FAILED + 1))
        FAILED_TESTS+=("$test_name")
        echo -e "  ${RED}FAIL${NC}  $test_name  (exit $exit_code)"
        if [[ -n "$output" ]]; then
            echo "$output" | sed 's/^/        /' | tail -10
        fi
    fi
}

run_signed_in_group() {
    local provider="$1"
    local expected_count="$2"
    local CONFORMANCE_SIGNED_IN_PROVIDER="$3"
    local CONFORMANCE_SIGNED_IN_MODEL="$4"
    export CONFORMANCE_SIGNED_IN_PROVIDER CONFORMANCE_SIGNED_IN_MODEL
    shift 4
    local group_total="$TOTAL"
    local group_passed="$PASSED"
    local filter tests test_script

    echo -e "\n${BOLD}Signed in with $provider${NC}"
    for filter in "$@"; do
        tests="$(discover_tests "$filter")" || return 1
        if [[ -z "$tests" ]]; then
            echo "Error: no tests match '$filter'" >&2
            return 1
        fi
        while IFS= read -r test_script; do
            run_test "$test_script"
        done <<< "$tests"
    done

    local selected=$((TOTAL - group_total))
    local passed=$((PASSED - group_passed))
    echo "$provider: $passed/$expected_count passed"
    if [[ "$selected" != "$expected_count" ]]; then
        echo "Error: expected $expected_count cases for $provider, selected $selected" >&2
        return 1
    fi
}

run_default_suite() {
    local filter="$1"
    local current_category=""
    local tests
    tests="$(discover_tests "$filter")" || return 1
    [[ -n "$tests" ]] || { echo "No conformance cases discovered" >&2; return 1; }
    while IFS= read -r test_script; do
        local rel_path
        rel_path="${test_script#"$SCRIPT_DIR"/}"
        local category
        category="${rel_path%%/*}"

        if [[ "$category" != "$current_category" ]]; then
            current_category="$category"
            echo -e "\n${BOLD}$category${NC}"
        fi

        run_test "$test_script"
    done <<< "$tests"
}

# ── Main ────────────────────────────────────────────────────────────
main() {
    local filter="${1:-}"
    local provider="${2:-all}"

    if [[ "$filter" == --signed-in ]]; then
        if [[ "$provider" != all && "$provider" != codex && "$provider" != claude && "$provider" != mixed && "$provider" != controls && "$provider" != gemini ]] || [[ "$#" -gt 2 ]]; then
            echo "Usage: $0 --signed-in [all|codex|claude|mixed|controls|gemini]" >&2
            return 1
        fi
        if [[ "${ATTRACTOR_BIN:-}" != /* || ! -x "$ATTRACTOR_BIN" ]]; then
            echo "Set ATTRACTOR_BIN to the absolute path of the branch-built executable" >&2
            return 1
        fi
        export CONFORMANCE_SIGNED_IN=1
        unset OPENAI_API_KEY CODEX_API_KEY CODEX_ACCESS_TOKEN OPENAI_BASE_URL \
            OPENAI_IDENTITY_TOKEN_FILE OPENAI_FEDERATED_CREDENTIAL_ID \
            OPENAI_API_BASE CODEX_BASE_URL CHATGPT_BASE_URL \
            ANTHROPIC_API_KEY ANTHROPIC_AUTH_TOKEN CLAUDE_CODE_OAUTH_TOKEN ANTHROPIC_BASE_URL \
            CLAUDE_CODE_USE_BEDROCK CLAUDE_CODE_USE_VERTEX CLAUDE_CODE_USE_FOUNDRY \
            CLAUDE_CODE_USE_MANTLE CLAUDE_CODE_SIMPLE GEMINI_API_KEY GOOGLE_API_KEY
        if [[ "$provider" != mixed && "$provider" != controls ]] && ! (
            cd "${TMPDIR:-/tmp}" && node --version && go version && python3 --version && ruby --version && gcc --version
        ) >/dev/null 2>&1; then
            echo "Signed-in generation fixtures require Node.js, Go, Python 3, Ruby, and a C compiler on PATH from a temporary directory." >&2
            return 1
        fi
    else
        unset CONFORMANCE_SIGNED_IN
    fi

    echo -e "${BOLD}Attractor Conformance Suite${NC}"
    echo "Binary: ${ATTRACTOR_BIN:-$HOME/bin/attractor}"
    "${ATTRACTOR_BIN:-$HOME/bin/attractor}" --version >/dev/null 2>&1 || true

    if [[ "$filter" == --signed-in ]]; then
        if [[ "$provider" == all || "$provider" == codex ]]; then
            run_signed_in_group Codex 10 openai gpt-6-astra \
                07-models/18-gpt-6-astra 08-coding-agent/02-gpt-5-3-codex
        fi
        if [[ "$provider" == all || "$provider" == claude ]]; then
            run_signed_in_group Claude 10 anthropic claude-sonnet-5-5 \
                07-models/14-claude-sonnet-5 08-coding-agent/04-claude-sonnet-5
        fi
        if [[ "$provider" == all || "$provider" == mixed ]]; then
            run_signed_in_group "Codex and Claude" 1 "" "" signed-in/mixed
        fi
        if [[ "$provider" == all || "$provider" == gemini ]]; then
            run_signed_in_group "Antigravity" 10 gemini gemini-helium \
                07-models/08-gemini-3-flash-preview 08-coding-agent/03-gemini-3-flash-preview
            run_signed_in_group "Antigravity controls" 1 "" "" signed-in/gemini
        fi
        if [[ "$provider" == all || "$provider" == controls ]]; then
            run_signed_in_group "Native controls" 3 "" "" signed-in/controls
        fi
    else
        run_default_suite "$filter"
    fi

    # Summary
    echo ""
    echo -e "${BOLD}────────────────────────────────────${NC}"
    echo -e "Total:   $TOTAL"
    echo -e "Passed:  ${GREEN}$PASSED${NC}"
    echo -e "Failed:  ${RED}$FAILED${NC}"
    echo -e "Skipped: ${YELLOW}$SKIPPED${NC}"

    if [[ ${#FAILED_TESTS[@]} -gt 0 ]]; then
        echo ""
        echo -e "${RED}Failed tests:${NC}"
        for t in "${FAILED_TESTS[@]}"; do
            echo "  - $t"
        done
        echo ""
        exit 1
    fi

    echo ""
    exit 0
}

main "$@"
