# Provider sign-in for fkyeah

Let users sign in once with each provider on the machine running fkyeah. A pipeline can use Codex for one stage and Claude Code for another. Future CLI, IDE, or desktop entry points can share the same provider selection and runner on that machine. A remote worker has its own authentication context.

## Provider integration

- **OpenAI.** Use the installed Codex CLI and its ChatGPT session for the first release. Start with `codex exec --json`. The direct ChatGPT-plan Responses preview requires streaming with client-owned history and excludes max_output_tokens and max_tool_calls. The API-key adapter currently sends a different request shape. For a future in-app account picker or direct Responses access, use OpenAI’s documented Sign in with ChatGPT flow for eligible open-source apps. Validate Responses feature and model coverage before promising parity with the API-key adapter. [Codex authentication](https://developers.openai.com/codex/auth) · [Codex evals](https://developers.openai.com/blog/eval-skills) · [Sign in with ChatGPT](https://developers.openai.com/siwc/token-sharing-open-source) · [Preview limits](https://developers.openai.com/siwc/token-sharing-open-source/preview-limitations)
- **Anthropic.** Run the user-installed, unmodified Claude Code CLI with `claude -p` and structured output. The user signs in with `claude auth login`. Keep subscription authentication and renewal inside Claude Code. Anthropic permits users to sign into its unmodified binary under its published conditions and restricts third-party Claude.ai login and credential handling. For direct Messages API access with account sign-in, evaluate `ant auth login` separately. It signs into a Claude Console workspace with its own billing and access requirements. [Claude Code policy](https://code.claude.com/docs/en/legal-and-compliance) · [Claude Code scripting](https://code.claude.com/docs/en/headless) · [Claude API authentication](https://platform.claude.com/docs/en/manage-claude/authentication)

## Implementation sequence

1. **Resolve the backend per stage.** Use the resolved provider and model after stylesheet application. Default to the provider's API key when set and its CLI sign-in otherwise. Share selection across run and resume, and offer `--provider-auth cli` and `--provider-auth api` to force a mode. Preserve simulation. Report missing binaries, missing or expired sessions, unavailable models, and rate limits with provider-specific diagnostics.
2. **Support both existing node types.** Integrate with `ICodergenBackend` for text-generation stages and the `coding_agent` handler for file-editing stages. Reuse prompt construction, working-directory resolution, stage outcomes, and artifact writing in `src/Attractor/Handlers.fs`. Use each CLI’s structured terminal events, exit status, and error signal to produce `response.md`, stage status, and tool output where available. Keep generation stages read-only with tools disabled wherever supported. Give coding stages a bounded working directory and explicit write and test permissions using the provider’s supported controls. Bound each process by the stage timeout and tear it down on cancellation. Keep provider tokens and raw credentials out of fkyeah configuration, checkpoints, and logs.
3. **Expose the limits of native agents.** Checkpoints, stage retries, and workflow routing stay with fkyeah. The provider CLI runs its own tool loop. Document which fkyeah controls carry over, particularly tool hooks, turn limits, thread resume, and usage reporting. Reject explicitly requested controls that the selected runner cannot enforce. Codex app-server and Claude session persistence support reusable threads. The Gemini ACP preset speaks ACP v1 to Antigravity CLI. Use the documented CLI output protocols for this branch and keep ACP available for actual ACP peers.
4. **Add a strict signed-in conformance path.** Reuse the `07-models` prompts, extraction, and executable output checks plus the `08-coding-agent` create and modify fixtures. Run the generated program and independently verify the agent’s resulting files and test behavior. Use the branch-built `ATTRACTOR_BIN`, temporary workspaces, and an environment with API-key and alternate auth overrides unset. Require a real successful result for the pinned provider and model. Missing auth, unsupported models, timeouts, quota errors, skipped cases, and empty test selections must fail this run. Preserve the existing Docker API-key mode and run the offline, mock HTTP, and ACP regressions as well.
5. **Document the new-machine flow.** List supported CLI versions and sign-in commands, explain where the provider process runs, and record the command and per-provider case counts for the acceptance run. Keep credentials in the providers’ normal stores.

## Acceptance

Run the following fixture matrix through the strict mode of `conformance/run-all.sh` with a fresh branch build.

| Signed-in runtime | Model | Generation fixtures | Coding-agent fixtures |
| --- | --- | --- | --- |
| Codex | `gpt-6-astra` | All eight in `07-models/18-gpt-6-astra` | Both in `08-coding-agent/02-gpt-6-astra`, parameterized with `gpt-6-astra` for signed-in runs |
| Claude Code | `claude-sonnet-5-5` | All eight in `07-models/14-claude-sonnet-5-5`, parameterized with `claude-sonnet-5-5` for signed-in runs | Both in `08-coding-agent/04-claude-sonnet-5-5`, parameterized with `claude-sonnet-5-5` for signed-in runs |

The signed-in run must report **10 passed per provider, zero failures, zero skips**, with live fkyeah stage outcomes and fixture assertions. Also run a mixed graph with one Codex stage and one Claude stage to verify routing under the same invocation. The extended suite adds three checks for native thread reuse and turn limits and an Antigravity ACP workspace-edit case.

These cases cover the workflow and artifact contracts of the existing tests through provider-owned runtimes. The existing key-based cases remain the live checks for the direct HTTP adapters and fkyeah-owned coding loop.

## Baseline on this Mac

- Codex CLI `0.177.4` reports ChatGPT sign-in. Its `gpt-5.3-codex` request failed because that model is unavailable with this ChatGPT account. A key-free, read-only prompt using `gpt-6-astra` returned the expected response and a completed turn.
- Claude Code `2.1.346` reports Claude.ai sign-in. Structured output showed that the CLI substituted Opus 5.5 when asked for `claude-sonnet-5`. An explicit `claude-sonnet-5-5` run completed successfully with Sonnet 5.5 as the reported model.
- The existing Codex and Claude suites selected for the baseline reported 20 skips with API keys unset. A native CLI smoke result establishes account and model access. The strict fkyeah conformance run is the branch completion gate.

## Implementation verification

The original strict run passed all 21 cases with API keys and alternate credential overrides unset. Codex and Claude Code each passed all ten pinned cases, and both providers completed stages in the mixed graph. This Mac used Node.js `26.15.0` and Go `1.27.5` selected through `mise` for the test process, with the .NET 10 build running on the installed .NET 11 runtime via `DOTNET_ROLL_FORWARD=Major`.
