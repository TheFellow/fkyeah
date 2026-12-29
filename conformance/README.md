# Attractor Conformance Test Suite

External black-box conformance tests for the `attractor` CLI binary. Categories 01-06 run in `--simulate` mode. Categories 07-08 support live API smoke tests with API keys. The signed-in run exercises a subset of those cases using Codex, Claude Code, and Antigravity sessions.

## Quick Start

```bash
# Run the full suite
./conformance/run-all.sh

# Run a single category
./conformance/run-all.sh 01-parsing

# Run a single test
./conformance/run-all.sh 03-execution/04-tool-success

# Run one model's tests
./conformance/run-all.sh 07-models/13-claude-opus-5-5
```

## Codex and Claude Code sign-in

Install Codex and Claude Code on the machine running fkyeah. Sign in using `codex login` and `claude auth login`. Check the active sessions with `codex login status` and `claude auth status`.

```bash
dotnet build src/Attractor.Cli/Attractor.Cli.fsproj -c Release
ATTRACTOR_BIN="$PWD/src/Attractor.Cli/bin/Release/net11.0/Attractor.Cli" \
  ./conformance/run-all.sh --signed-in
```

The full run expects 10 passes for Codex with `gpt-6-astra`, 10 passes for Claude Code with `claude-sonnet-5-5`, 10 passes for Antigravity with `gemini-helium`, one mixed-provider pipeline, three thread and turn-control cases, and one Antigravity workspace-edit case (35 total). Install Antigravity CLI and sign in with `agy acp --login` for the Google case. All three providers run all eight generation scenarios and both coding-agent scenarios. The runner pins each temporary pipeline to the selected signed-in model and checks its provider, model, and authentication metadata on completion. The Google signed-in cases also select the Gemini ACP preset.

Append `codex`, `claude`, `mixed`, `controls`, or `gemini` to rerun just that group. Skips and missing scenarios fail the run. The runner unsets API keys and alternate credential overrides and invokes fkyeah with automatic authentication. `CONFORMANCE_TIMEOUT_SIGNED_IN` sets the per-case timeout in seconds, with a default of 300.

The generation fixtures run in temporary directories. Put Node.js, Go, Python 3, Ruby, and a C compiler on `PATH` for the entire test process if your version manager selects runtimes by directory.

## Docker (Recommended for CI)

The Docker container pins all language runtimes for reproducible runs.

```bash
# Build and run the full suite
./conformance/docker-run.sh

# Run just the model matrix
./conformance/docker-run.sh 07-models

# Run one model's tests
./conformance/docker-run.sh 07-models/13-claude-opus-5-5

# Run a single scenario across one model
./conformance/docker-run.sh 07-models/18-gpt-6-astra/05-c-sum-integers
```

API keys are forwarded automatically from the host environment.

## Requirements

### Local (without Docker)
- `bash` 4+
- `jq` for JSON assertions
- `timeout` (coreutils)
- `attractor` binary (default: `~/bin/attractor`, override with `ATTRACTOR_BIN`)
- For 07-models e2e tests: `python3`, `node`, `go`, `ruby`, `gcc`, `bash`

### Docker
- Docker

## Structure

```
conformance/
  lib.sh              # Shared helpers (setup, assertions, cleanup)
  run-all.sh          # Runner: discovers tests, runs them, prints summary
  Dockerfile          # Multi-stage: build attractor + all runtimes
  docker-run.sh       # Convenience: build image, forward API keys, run
  README.md           # This file
  01-parsing/         # 9 tests — DOT parser acceptance
  02-validation/      # 12 tests — lint rules and synopsis classification
  03-execution/       # 16 tests — engine behavior (tools, gates, routing)
  04-context/         # 6 tests — context propagation and edge conditions
  05-parallel/        # 2 tests — fan-out/fan-in
  06-artifacts/       # 5 tests — manifest, checkpoint, stage files, outcomes
  07-models/          # 40 generation and execution cases, eight per model
  08-coding-agent/    # Eight coding-agent cases, two per model
```

## Test Matrix (07-models)

| Model | API credential |
|-------|----------------|
| claude-opus-5-5 | `ANTHROPIC_API_KEY` |
| claude-sonnet-5-5 | `ANTHROPIC_API_KEY` |
| gpt-5.6-luna | `OPENAI_API_KEY` |
| gpt-6-astra | `OPENAI_API_KEY` |
| gemini-3.5-flash-lite | `GEMINI_API_KEY` |

The active matrix uses models that returned the requested model on the signed-in validation account, plus Gemini Flash-Lite verified through the HTTP API. Account access and API quota vary. The catalog retains exact API pins for models still offered by their provider. Retired catalog entries have historical pricing for recorded runs. These include Claude Sonnet 4.5, GPT-5.1 Codex Mini, GPT-5.2 Codex, GPT-5 Mini and Nano, and Gemini 3.1 Flash-Lite Preview. Google now redirects Gemini 2.5 Pro and Flash requests to other models, so both original IDs are also historical. [Anthropic model status](https://platform.claude.com/docs/en/about-claude/model-deprecations) · [OpenAI shutdown dates](https://developers.openai.com/api/docs/deprecations) · [Gemini deprecations](https://aistudio.google.com/docs/deprecations)

| Scenario | Language | Problem | Expected Output |
|----------|----------|---------|-----------------|
| 01-python-fizzbuzz | Python | FizzBuzz 1-20 | "FizzBuzz", "Fizz", "Buzz" |
| 02-javascript-fibonacci | JavaScript | First 10 Fibonacci | "34", "13" |
| 03-go-reverse-string | Go | Reverse "Hello, World!" | "!dlroW ,olleH" |
| 04-ruby-factorial | Ruby | Factorial of 10 | "3628800" |
| 05-c-sum-integers | C | Sum 1-100 | "5050" |
| 06-bash-prime-checker | Bash | Is 97 prime? | "prime" |
| 07-python-temp-converter | Python | 100C to F | "212" |
| 08-python-multi-file | Python | Multi-file project | imports work across files |

Each test is a folder containing:

| File | Purpose |
|------|---------|
| `pipeline.dot` | The DOT pipeline under test |
| `test.sh` | Test script (sources `lib.sh`, runs assertions) |
| `README.md` | What this test validates |

## Environment Variables

| Variable | Default | Purpose |
|----------|---------|---------|
| `ATTRACTOR_BIN` | `~/bin/attractor` | Path to attractor binary |
| `CONFORMANCE_TIMEOUT` | `30` | Per-test timeout in seconds |
| `ANTHROPIC_API_KEY` | — | Required for Anthropic model smoke tests (07-models/08-coding-agent) |
| `OPENAI_API_KEY` | — | Required for OpenAI model smoke tests (07-models/08-coding-agent) |
| `GEMINI_API_KEY` | — | Required for Gemini model smoke tests (07-models/08-coding-agent) |

## Adding a New Test

1. Create a folder under the appropriate category: `conformance/03-execution/13-my-test/`
2. Add `pipeline.dot` with the pipeline to test
3. Add `test.sh` sourcing the shared library:

```bash
#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "${BASH_SOURCE[0]}")/../../lib.sh"
setup

run_pipeline "$TEST_DIR/pipeline.dot"
assert_exit_code 0 "$PIPELINE_EXIT"
assert_file_exists "$LOGS_DIR/manifest.json"

pass "my test description"
```

4. Add `README.md` documenting what the test validates
5. Run it: `./conformance/run-all.sh 03-execution/13-my-test`

## Regenerating the Model Matrix

To regenerate all 40 model tests from the template:

```bash
cd conformance/07-models
bash _generate.sh
```

## Available Assertions

| Function | Arguments | Description |
|----------|-----------|-------------|
| `run_pipeline` | `<dot_file> [args...]` | Run attractor with `--simulate --auto-approve --quiet` |
| `run_pipeline_live` | `<dot_file> [args...]` | Run attractor with `--auto-approve --quiet` (real API calls) |
| `run_validate` | `<dot_file>` | Run `attractor --validate` |
| `require_env` | `<var_name>` | Skip test if environment variable is not set |
| `assert_exit_code` | `<expected> <actual>` | Check process exit code |
| `assert_file_exists` | `<path>` | Check file exists |
| `assert_dir_exists` | `<path>` | Check directory exists |
| `assert_contains` | `<string> <needle>` | Fixed-string match in output |
| `assert_contains_regex` | `<string> <pattern>` | Regex match in output |
| `assert_not_contains` | `<string> <needle>` | Absence check |
| `assert_json_field` | `<file> <jq_expr> <value>` | JSON field equals value |
| `assert_json_field_exists` | `<file> <jq_expr>` | JSON field is present and non-null |
| `assert_json_array_contains` | `<file> <jq_expr> <value>` | Value is in JSON array |
| `assert_completed_nodes` | `<checkpoint> <node...>` | Nodes appear in completed_nodes |
| `assert_node_outcome` | `<logs_dir> <node> <outcome>` | Node status.json has expected outcome |
| `pass` | `[message]` | Mark test as passed (exit 0) |
| `fail` | `[message]` | Mark test as failed (exit 1) |
| `skip` | `[message]` | Mark test as skipped (exit 77) |

## CI

The suite runs nightly via `.github/workflows/conformance.yml` using Docker for reproducible builds. Any failure fails the workflow.
