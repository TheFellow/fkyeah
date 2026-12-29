module NativeProviderCliTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open Xunit

let private codexFixture =
    """#!/bin/sh
case "$1 $2" in
    'login status')
        if [ "${FK_TEST_CODEX_LOGGED_IN:-true}" != true ]; then
            printf '%s\n' 'Not logged in' >&2
            exit 1
        fi
        printf '%s\n' 'Logged in using ChatGPT'
        ;;
    exec*)
        case " $* " in
            *' gpt-6-astra '*) ;;
            *) exit 61 ;;
        esac
        printf '%s\n' "$@" > codex.args
        printf '%s\n' ran > codex.called
        printf '%s\n' '{"type":"item.completed","item":{"type":"agent_message","text":"CODEX_RESPONSE"}}'
        if [ "${FK_TEST_CODEX_TURN_FAILS:-false}" = true ]; then
            printf '%s\n' '{"type":"turn.failed","error":{"message":"model not found"}}'
        else
            printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":100,"cached_input_tokens":70,"output_tokens":2}}'
        fi
        ;;
    *) exit 62 ;;
esac
"""

let private claudeFixture =
    """#!/bin/sh
case "$1 $2" in
    'auth status')
        printf '%s\n' '{"loggedIn":true,"authMethod":"claude.ai","apiProvider":"firstParty"}'
        ;;
    *)
        case " $* " in
            *' claude-sonnet-5-5 '*) ;;
            *) exit 63 ;;
        esac
        printf '%s\n' "$@" > claude.args
        printf '%s\n' 'written by Claude' > created.txt
        printf '%s\n' '{"type":"system","subtype":"init","model":"claude-sonnet-5-5"}'
        printf '%s\n' '{"type":"user","tool_use_result":{"stdout":"CLAUDE_TOOL","stderr":""}}'
        printf '%s\n' '{"type":"result","subtype":"success","is_error":false,"result":"CLAUDE_RESPONSE","usage":{"input_tokens":7,"cache_creation_input_tokens":3,"cache_read_input_tokens":10,"output_tokens":5},"total_cost_usd":0.0123,"modelUsage":{"claude-sonnet-5-5":{"costBasis":"list"}}}'
        ;;
esac
"""

let private withFixture (test: string -> unit) =
    let directory = Directory.CreateTempSubdirectory("fkyeah-native-test-")

    try
        let bin = directory.CreateSubdirectory("bin")

        for name, script in [ "codex", codexFixture; "claude", claudeFixture ] do
            let path = Path.Combine(bin.FullName, name)
            File.WriteAllText(path, script)
            File.SetUnixFileMode(path, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

        test directory.FullName
    finally
        directory.Delete(true)

let private runCli
    (root: string)
    (dot: string)
    (args: string list)
    (environment: (string * string) list)
    : int * string =
    let source = Path.Combine(root, "pipeline.dot")
    File.WriteAllText(source, dot)

    let cliAssembly = typeof<Program.LlmBackend>.Assembly.Location
    let dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")

    let executable =
        if String.IsNullOrWhiteSpace(dotnet) then
            "dotnet"
        else
            dotnet

    let start = ProcessStartInfo(executable)
    start.UseShellExecute <- false
    start.WorkingDirectory <- root
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for arg in [ cliAssembly; source; "--logs"; Path.Combine(root, "logs") ] @ args do
        start.ArgumentList.Add(arg)

    let path = Path.Combine(root, "bin")
    start.Environment["PATH"] <- path + string Path.PathSeparator + start.Environment["PATH"]
    start.Environment["HOME"] <- root

    for name in
        [ "GEMINI_API_KEY"
          "OPENROUTER_API_KEY"
          "OPENAI_API_KEY"
          "CODEX_API_KEY"
          "CODEX_ACCESS_TOKEN"
          "OPENAI_IDENTITY_TOKEN_FILE"
          "OPENAI_FEDERATED_CREDENTIAL_ID"
          "OPENAI_BASE_URL"
          "OPENAI_API_BASE"
          "CODEX_BASE_URL"
          "CHATGPT_BASE_URL"
          "ANTHROPIC_API_KEY"
          "ANTHROPIC_AUTH_TOKEN"
          "ANTHROPIC_BASE_URL"
          "CLAUDE_CODE_OAUTH_TOKEN"
          "CLAUDE_CODE_USE_BEDROCK"
          "CLAUDE_CODE_USE_VERTEX"
          "CLAUDE_CODE_USE_FOUNDRY"
          "CLAUDE_CODE_USE_MANTLE"
          "CLAUDE_CODE_SIMPLE" ] do
        start.Environment.Remove(name) |> ignore

    for name, value in environment do
        start.Environment[name] <- value

    use cli = Process.Start(start)
    let stdout = cli.StandardOutput.ReadToEndAsync()
    let stderr = cli.StandardError.ReadToEndAsync()

    if not (cli.WaitForExit(30_000)) then
        cli.Kill(true)
        failwith "The fixture CLI did not exit within 30 seconds."

    cli.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()

let private codexPipeline =
    """
digraph NativeCodex {
    graph [default_max_retry=0]
    start [shape=Mdiamond]
    generate [shape=box, llm_model="gpt-6-astra", prompt="Respond with fixed text"]
    done [shape=Msquare]
    start -> generate -> done
}
"""

let private stageFile (root: string) (node: string) (file: string) = Path.Combine(root, "logs", node, file)

let private status (root: string) (node: string) (key: string) =
    let path = stageFile root node "status.json"
    use document = JsonDocument.Parse(File.ReadAllText(path))
    document.RootElement.GetProperty(key).GetString()

let private assertNativeProvider (root: string) (node: string) (provider: string) (model: string) =
    use document =
        JsonDocument.Parse(File.ReadAllText(stageFile root node "status.json"))

    let context = document.RootElement.GetProperty("context_updates")
    Assert.Equal("cli", context.GetProperty("llm.auth").GetString())
    Assert.Equal(provider, context.GetProperty("llm.provider").GetString())
    Assert.Equal(model, context.GetProperty("llm.model").GetString())

[<Fact>]
let ``Status reports available authentication without running a stage or printing key values`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli root codexPipeline [ "--status" ] [ "ANTHROPIC_API_KEY", "fixture-key-must-not-leak" ]

            Assert.True((exitCode = 0), output)
            Assert.Contains("OpenAI: CLI sign-in", output)
            Assert.Contains("Anthropic: API key", output)
            Assert.Contains("API key (ANTHROPIC_API_KEY): configured", output)
            Assert.Contains("Unset credential or endpoint overrides for claude (ANTHROPIC_API_KEY)", output)
            Assert.Contains("Gemini: Unavailable", output)
            Assert.DoesNotContain("fixture-key-must-not-leak", output)
            Assert.False(Directory.Exists(Path.Combine(root, "logs")))
            Assert.Empty(Directory.GetFiles(root, "codex.called", SearchOption.AllDirectories))
            Assert.Empty(Directory.GetFiles(root, "created.txt", SearchOption.AllDirectories)))

[<Fact>]
let ``Native sign in applies supported controls and preserves text and coding artifacts`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let workspace = Directory.CreateDirectory(Path.Combine(root, "work"))

            let dot =
                """
digraph Mixed {
    graph [default_max_retry=0, model_stylesheet="#generate { llm_model: gpt-6-astra; } #edit { llm_model: claude-sonnet-5-5; }"]
    start [shape=Mdiamond]
    generate [shape=box, prompt="Respond with fixed text"]
    edit [shape=tab, cwd="work", max_turns=7, system_prompt="Follow repository guidance",
          reasoning_effort="low",
          prompt="Create created.txt in the current directory and check its contents"]
    done [shape=Msquare]
    start -> generate -> edit -> done
}
"""

            let exitCode, output = runCli root dot [] []
            Assert.True((exitCode = 0), output)

            let args = File.ReadAllLines(Path.Combine(workspace.FullName, "claude.args"))

            for value in
                [ "--max-turns"
                  "7"
                  "--effort"
                  "low"
                  "--append-system-prompt"
                  "Follow repository guidance" ] do
                Assert.Contains(value, args)

            Assert.Contains("CLI sign-in (openai): completed=1 (in=100 out=2", output)
            Assert.Contains("CLI sign-in (anthropic): completed=1 (in=20 out=5", output)
            Assert.Contains("Provider list-price estimate: $0.0123", output)
            Assert.DoesNotContain("Total: $0.0000", output)
            Assert.Equal("success", status root "generate" "outcome")
            Assert.Equal("success", status root "edit" "outcome")
            assertNativeProvider root "generate" "openai" "gpt-6-astra"
            assertNativeProvider root "edit" "anthropic" "claude-sonnet-5-5"
            Assert.Contains("read-only", File.ReadAllLines(Path.Combine(root, "codex.args")))
            Assert.Contains("--restricted", File.ReadAllLines(Path.Combine(workspace.FullName, "claude.args")))
            Assert.Equal("CODEX_RESPONSE", File.ReadAllText(stageFile root "generate" "response.md").Trim())
            Assert.Equal("CLAUDE_RESPONSE", File.ReadAllText(stageFile root "edit" "response.md").Trim())
            Assert.Equal("CLAUDE_TOOL", File.ReadAllText(stageFile root "edit" "tool_output.txt").Trim())
            Assert.Equal("written by Claude", File.ReadAllText(Path.Combine(workspace.FullName, "created.txt")).Trim()))

[<Fact>]
let ``Signed-in coding stages allow explicit full access without auto-approve`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let codexWorkspace = Directory.CreateDirectory(Path.Combine(root, "codex-work"))

            let dot =
                """
digraph Yolo {
    graph [default_max_retry=0]
    start [shape=Mdiamond]
    generate [shape=box, llm_model="gpt-6-astra", prompt="Generate text"]
    codex_edit [shape=tab, llm_model="gpt-6-astra", cwd="codex-work", prompt="Edit the workspace"]
    claude_edit [shape=tab, llm_model="claude-sonnet-5-5", prompt="Edit the workspace"]
    done [shape=Msquare]
    start -> generate -> codex_edit -> claude_edit -> done
}
"""

            let exitCode, output = runCli root dot [ "--provider-auth"; "cli"; "--yolo" ] []
            Assert.True((exitCode = 0), output)
            Assert.Contains("read-only", File.ReadAllLines(Path.Combine(root, "codex.args")))

            Assert.Contains(
                "danger-full-access",
                File.ReadAllLines(Path.Combine(codexWorkspace.FullName, "codex.args"))
            )

            let claudeArgs = File.ReadAllLines(Path.Combine(root, "claude.args"))
            Assert.Contains("--dangerously-skip-permissions", claudeArgs)
            Assert.Contains("""{"sandbox":{"enabled":false}}""", claudeArgs)
            Assert.DoesNotContain("--restricted", claudeArgs))

[<Fact>]
let ``Signed-in usage counts completed runs across loop restarts`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let dot =
                """
digraph UsageAcrossRestarts {
    graph [default_max_retry=0]
    start [shape=Mdiamond]
    generate [shape=box, llm_model="gpt-6-astra", prompt="Respond with fixed text"]
    check [shape=parallelogram, tool_command="test -f visited || { touch visited; exit 1; }"]
    done [shape=Msquare]
    start -> generate -> check
    check -> generate [condition="outcome=fail", loop_restart=true]
    check -> done [condition="outcome=success"]
}
"""

            let exitCode, output = runCli root dot [] []
            Assert.True((exitCode = 0), output)
            Assert.Contains("CLI sign-in (openai): completed=2 (in=200 out=4", output))

[<Fact>]
let ``A failed native login fails the live stage without calling the model`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli root codexPipeline [] [ "FK_TEST_CODEX_LOGGED_IN", "false" ]

            Assert.True(exitCode <> 0, output)
            Assert.Equal("fail", status root "generate" "outcome")
            Assert.Contains("codex login", status root "generate" "failure_reason", StringComparison.OrdinalIgnoreCase)
            Assert.False(File.Exists(stageFile root "generate" "response.md"))
            Assert.Empty(Directory.GetFiles(root, "codex.called", SearchOption.AllDirectories)))

[<Fact>]
let ``Native sign in rejects API credentials without calling the model`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli
                    root
                    codexPipeline
                    [ "--provider-auth"; "cli" ]
                    [ "OPENAI_API_KEY", "fixture-key-must-not-leak" ]

            Assert.True(exitCode <> 0, output)
            Assert.Contains("OPENAI_API_KEY", status root "generate" "failure_reason")
            Assert.DoesNotContain("fixture-key-must-not-leak", output)
            Assert.Empty(Directory.GetFiles(root, "codex.called", SearchOption.AllDirectories)))

[<Fact>]
let ``A key for another provider does not disable automatic sign in`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli root codexPipeline [] [ "ANTHROPIC_API_KEY", "fixture-key" ]

            Assert.True((exitCode = 0), output)
            assertNativeProvider root "generate" "openai" "gpt-6-astra")

[<Fact>]
let ``Explicit API mode requires a key even when a CLI session is available`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output = runCli root codexPipeline [ "--provider-auth"; "api" ] []

            Assert.True(exitCode <> 0, output)
            Assert.Contains("Configure the provider API key", output)
            Assert.Empty(Directory.GetFiles(root, "codex.called", SearchOption.AllDirectories)))

[<Fact>]
let ``A native terminal failure overrides previous response text and exit zero`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli root codexPipeline [] [ "FK_TEST_CODEX_TURN_FAILS", "true" ]

            Assert.True(exitCode <> 0, output)
            Assert.Equal("fail", status root "generate" "outcome")
            Assert.False(File.Exists(stageFile root "generate" "response.md")))

[<Fact>]
let ``Resume retries a recorded provider failure with no recovery edge`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let exitCode, output =
                runCli root codexPipeline [] [ "FK_TEST_CODEX_TURN_FAILS", "true" ]

            Assert.True(exitCode <> 0, output)

            let resumeCode, resumeOutput =
                runCli
                    root
                    codexPipeline
                    [ "--resume"; Path.Combine(root, "logs") ]
                    [ "FK_TEST_CODEX_TURN_FAILS", "true" ]

            Assert.True(resumeCode <> 0, resumeOutput)
            Assert.Contains("model gpt-6-astra is unavailable", resumeOutput)
            Assert.Equal("fail", status root "generate" "outcome")

            let recoveredCode, recoveredOutput =
                runCli root codexPipeline [ "--resume"; Path.Combine(root, "logs") ] []

            Assert.True((recoveredCode = 0), recoveredOutput)
            Assert.Equal("success", status root "generate" "outcome")
            assertNativeProvider root "generate" "openai" "gpt-6-astra")

[<Fact>]
let ``Signed-in stages reject unenforceable limits before invoking the agent`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let dot = codexPipeline.Replace("shape=box", "shape=box, max_tokens=12")
            let code, _ = runCli root dot [] []
            Assert.NotEqual(0, code)
            Assert.False(File.Exists(Path.Combine(root, "codex.called")))
            Assert.Contains("cannot enforce max_tokens", File.ReadAllText(stageFile root "generate" "status.json")))

[<Fact>]
let ``Zero turn limit keeps workspace sandbox and coding effort defaults`` () =
    if not (OperatingSystem.IsWindows()) then
        withFixture (fun root ->
            let dot = codexPipeline.Replace("shape=box", "shape=tab, max_turns=0")
            let code, output = runCli root dot [] []
            Assert.True((code = 0), output)
            let args = File.ReadAllLines(Path.Combine(root, "codex.args"))
            Assert.Contains("workspace-write", args)
            Assert.Contains("model_reasoning_effort=\"high\"", args))
