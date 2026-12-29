namespace Attractor

open System
open System.ComponentModel
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading

module NativeProviderRunner =

    type Access =
        | ReadOnly
        | WorkspaceWrite
        | FullAccess

    type Request =
        { Provider: string
          Model: string
          NodeId: string
          Interactive: bool
          Persist: bool
          PriorThread: string option
          Instructions: string
          Effort: string
          MaxTurns: int option
          Prompt: string
          WorkingDirectory: string
          Timeout: TimeSpan
          Access: Access }

    type Usage =
        { InputTokens: int64
          OutputTokens: int64
          ListCostUsd: decimal option }

    type Response =
        { Text: string
          ThreadId: string option
          ToolOutput: string
          Usage: Usage option }

    type private ProcessOutput =
        { ExitCode: int
          Stdout: string
          Stderr: string }

    let private execute (binary: string) cwd args (prompt: string) (token: CancellationToken) =
        let info = ProcessStartInfo(binary)
        info.WorkingDirectory <- cwd
        info.UseShellExecute <- false
        info.RedirectStandardInput <- true
        info.RedirectStandardOutput <- true
        info.RedirectStandardError <- true

        for arg in args do
            info.ArgumentList.Add(arg)

        use child = new Process(StartInfo = info)

        try
            token.ThrowIfCancellationRequested()
            child.Start() |> ignore

            try
                let stdout = child.StandardOutput.ReadToEndAsync(token)
                let stderr = child.StandardError.ReadToEndAsync(token)

                // The child can exit early (e.g. argument parsing failed) before reading stdin.
                try
                    child.StandardInput.WriteAsync(prompt.AsMemory(), token).GetAwaiter().GetResult()
                    child.StandardInput.Close()
                with :? IOException ->
                    ()

                child.WaitForExitAsync(token).GetAwaiter().GetResult()

                Ok
                    { ExitCode = child.ExitCode
                      Stdout = stdout.GetAwaiter().GetResult()
                      Stderr = stderr.GetAwaiter().GetResult() }
            finally
                try
                    // Terminate descendants as well as the CLI if the stage is cancelled.
                    if not child.HasExited then
                        child.Kill(entireProcessTree = true)
                with
                | :? InvalidOperationException
                | :? Win32Exception -> ()
        with
        | :? Win32Exception when not (Directory.Exists(cwd)) -> Error "Provider working directory does not exist"
        | :? Win32Exception -> Error $"Cannot launch {binary}. Install or update the provider CLI and check PATH."
        | :? IOException -> Error $"Could not communicate with the {binary} CLI"

    let private field = JsonRpc.StdioPeer.field
    let private stringField = JsonRpc.StdioPeer.str

    let private tokenCount name json =
        let value = field name json

        if value.ValueKind = JsonValueKind.Number then
            match value.TryGetInt64() with
            | true, count when count >= 0L -> Some count
            | _ -> None
        else
            None

    let private readUsage cacheFields listCost json =
        match tokenCount "input_tokens" json, tokenCount "output_tokens" json with
        | Some input, Some output ->
            let cacheInput =
                cacheFields
                |> List.sumBy (fun key -> tokenCount key json |> Option.defaultValue 0L)

            Some
                { InputTokens = input + cacheInput
                  OutputTokens = output
                  ListCostUsd = listCost }
        | _ -> None

    let private claudeListCost event =
        let models = field "modelUsage" event
        let total = field "total_cost_usd" event

        if
            models.ValueKind = JsonValueKind.Object
            && total.ValueKind = JsonValueKind.Number
        then
            let entries = models.EnumerateObject() |> Seq.toArray

            if
                entries.Length > 0
                && entries
                   |> Array.forall (fun entry -> stringField "costBasis" entry.Value = "list")
            then
                match total.TryGetDecimal() with
                | true, cost when cost >= 0m -> Some cost
                | _ -> None
            else
                None
        else
            None

    let private parseJson (consume: JsonElement -> 'Result) (raw: string) =
        try
            use document = JsonDocument.Parse(raw)
            Some(consume document.RootElement)
        with :? JsonException ->
            None

    let private diagnose binary model (output: ProcessOutput) =
        let diagnostics = output.Stdout + "\n" + output.Stderr

        let has (value: string) =
            diagnostics.Contains(value, StringComparison.OrdinalIgnoreCase)

        // Raw provider diagnostics can contain account data, prompts, URLs and credentials.
        if
            has "not logged in"
            || has "please run /login"
            || has "authentication"
            || has "401"
        then
            let command =
                if binary = "codex" then
                    "codex login"
                else
                    "claude auth login"

            $"{binary} authentication failed. Sign in again with {command}."
        elif has "rate limit" || has "usage limit" || has "quota" || has "429" then
            $"{binary} reached an account usage or rate limit for model {model}."
        elif
            has "not supported"
            || has "model not found"
            || has "does not exist"
            || has "access to the model"
        then
            $"{binary} model {model} is unavailable with the current account."
        elif has "unexpected argument" || has "unknown option" then
            $"Installed {binary} lacks required runner flags. Update the provider CLI."
        elif has "sandbox" && (has "unavailable" || has "failed" || has "denied") then
            $"{binary} could not complete the request with its sandbox enabled."
        else
            $"{binary} did not complete a successful request for model {model} (exit {output.ExitCode})."

    let private codexResponse model output =
        let mutable completed = false
        let mutable answer = ""
        let mutable usage = None
        let toolOutput = ResizeArray<string>()

        let consume event =
            match stringField "type" event with
            | "turn.completed" ->
                completed <- true
                usage <- readUsage [] None (field "usage" event)
            | "turn.failed" -> completed <- false
            | "item.completed" ->
                let item = field "item" event

                match stringField "type" item with
                | "agent_message" -> answer <- stringField "text" item
                | "command_execution" -> toolOutput.Add(stringField "aggregated_output" item)
                | _ -> ()
            | _ -> ()

        for line in output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) do
            parseJson consume line |> ignore

        if output.ExitCode = 0 && completed && not (String.IsNullOrWhiteSpace(answer)) then
            Ok
                { Text = answer
                  ThreadId = None
                  ToolOutput = String.concat "\n" toolOutput
                  Usage = usage }
        else
            Error(diagnose "codex" model output)

    let private claudeResponse (model: string) output =
        let mutable success = false
        let mutable answer = ""
        let mutable exceededTurns = false
        let mutable differentModel = false
        let mutable sessionId = None
        let mutable usage = None
        let toolOutput = ResizeArray<string>()

        let consume event =
            match stringField "type" event with
            | "user" ->
                let result = field "tool_use_result" event

                for key in [ "stdout"; "stderr" ] do
                    let value = stringField key result

                    if not (String.IsNullOrWhiteSpace(value)) then
                        toolOutput.Add(value)
            | "result" ->
                exceededTurns <- stringField "subtype" event = "error_max_turns"

                success <-
                    stringField "subtype" event = "success"
                    && (field "is_error" event).ValueKind = JsonValueKind.False

                let id = stringField "session_id" event

                if Guid.TryParse(id) |> fst then
                    sessionId <- Some id

                answer <- stringField "result" event
                let modelUsage = field "modelUsage" event

                usage <-
                    readUsage
                        [ "cache_read_input_tokens"; "cache_creation_input_tokens" ]
                        (claudeListCost event)
                        (field "usage" event)

                if
                    model.StartsWith("claude-", StringComparison.Ordinal)
                    && modelUsage.ValueKind = JsonValueKind.Object
                then
                    differentModel <- modelUsage.EnumerateObject() |> Seq.forall (fun entry -> entry.Name <> model)
            | _ -> ()

        for line in output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries) do
            parseJson consume line |> ignore

        if exceededTurns then
            Error "Claude Code reached the stage max_turns limit."
        elif differentModel then
            Error $"Claude Code reported using a different model than {model}. Select an eligible model explicitly."
        elif output.ExitCode = 0 && success && not (String.IsNullOrWhiteSpace(answer)) then
            Ok
                { Text = answer
                  ThreadId = sessionId
                  ToolOutput = String.concat "\n" toolOutput
                  Usage = usage }
        else
            Error(diagnose "claude" model output)

    let private checkAuthentication binary token =
        let args, login =
            if binary = "codex" then
                [ "login"; "status" ], "codex login"
            else
                [ "auth"; "status"; "--json" ], "claude auth login"

        execute binary (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) args "" token
        |> Result.bind (fun output ->
            let matches =
                if binary = "codex" then
                    [ output.Stdout.Trim(); output.Stderr.Trim() ]
                    |> List.contains "Logged in using ChatGPT"
                else
                    parseJson
                        (fun value ->
                            (field "loggedIn" value).ValueKind = JsonValueKind.True
                            && stringField "authMethod" value = "claude.ai"
                            && stringField "apiProvider" value = "firstParty")
                        output.Stdout
                    |> Option.defaultValue false

            if output.ExitCode = 0 && matches then
                Ok()
            else
                Error $"No supported account sign-in found for {binary}. Run {login}.")

    let private codexArguments request =
        let sandbox =
            match request.Access with
            | ReadOnly -> "read-only"
            | WorkspaceWrite -> "workspace-write"
            | FullAccess -> "danger-full-access"

        [ "exec"
          "--ignore-user-config"
          "--ignore-rules"
          "--skip-git-repo-check"
          "--ephemeral"
          "--color=never"
          "--sandbox"
          sandbox
          "--json"
          "-c"
          "approval_policy=\"never\""
          "-c"
          "model_provider=\"openai\""
          "-c"
          "mcp_servers={}"
          "-c"
          "web_search=\"disabled\""
          "-c"
          "sandbox_workspace_write.writable_roots=[]"
          "-c"
          "sandbox_workspace_write.network_access=false"
          if request.Instructions <> "" then
              "-c"
              "developer_instructions=" + JsonSerializer.Serialize(request.Instructions)
          if request.Effort <> "" then
              "-c"
              "model_reasoning_effort=" + JsonSerializer.Serialize(request.Effort)
          "-m"
          request.Model
          "-" ]

    let private claudeArguments request =
        let accessArguments =
            match request.Access with
            | FullAccess ->
                [ "--dangerously-skip-permissions"
                  "--settings"
                  """{"sandbox":{"enabled":false}}""" ]
            | access ->
                let tools =
                    if access = WorkspaceWrite then
                        "Read,Write,Edit,Bash"
                    else
                        ""

                let permissions = if access = WorkspaceWrite then "acceptEdits" else "plan"

                [ "--restricted"
                  "--permission-mode"
                  permissions
                  "--settings"
                  """{"sandbox":{"enabled":true,"autoAllowBashIfSandboxed":true,"allowUnsandboxedCommands":false,"failIfUnavailable":true}}"""
                  "--tools"
                  tools ]

        [ "-p"
          if request.Instructions <> "" then
              "--append-system-prompt"
              request.Instructions
          if request.Effort <> "" then
              "--effort"
              request.Effort
          match request.MaxTurns with
          | Some turns ->
              "--max-turns"
              turns.ToString(Globalization.CultureInfo.InvariantCulture)
          | None -> ()
          "--system-prompt-snapshot"
          "off"
          "--safe-mode"
          "--strict-mcp-config"
          "--disallowed-tools"
          "mcp__*"
          match request.Persist, request.PriorThread with
          | true, Some id ->
              "--resume"
              id
          | true, None -> ()
          | false, _ -> "--no-session-persistence"
          "--disable-slash-commands"
          "--output-format"
          "stream-json"
          "--verbose"
          "--model"
          request.Model
          "--permission-prompts"
          "none" ]
        @ accessArguments

    let private codexOverrides =
        [ "OPENAI_API_KEY"
          "CODEX_API_KEY"
          "CODEX_ACCESS_TOKEN"
          "OPENAI_IDENTITY_TOKEN_FILE"
          "OPENAI_FEDERATED_CREDENTIAL_ID"
          "OPENAI_BASE_URL"
          "OPENAI_API_BASE"
          "CODEX_BASE_URL"
          "CHATGPT_BASE_URL" ]

    let private claudeOverrides =
        [ "ANTHROPIC_API_KEY"
          "ANTHROPIC_AUTH_TOKEN"
          "ANTHROPIC_BASE_URL"
          "CLAUDE_CODE_OAUTH_TOKEN"
          "CLAUDE_CODE_USE_BEDROCK"
          "CLAUDE_CODE_USE_VERTEX"
          "CLAUDE_CODE_USE_FOUNDRY"
          "CLAUDE_CODE_USE_MANTLE"
          "CLAUDE_CODE_SIMPLE" ]

    let private providerSettings provider =
        match provider with
        | "openai" -> Some("codex", codexOverrides, codexArguments, codexResponse)
        | "anthropic" -> Some("claude", claudeOverrides, claudeArguments, claudeResponse)
        | _ -> None

    let supportsProvider provider =
        providerSettings provider |> Option.isSome

    let private checkSignIn binary overrides token =
        let overridden =
            overrides
            |> List.filter (Environment.GetEnvironmentVariable >> String.IsNullOrEmpty >> not)

        if overridden.IsEmpty then
            checkAuthentication binary token
        else
            let names = String.concat ", " overridden
            Error $"Unset credential or endpoint overrides for {binary} ({names})."

    let signInStatus provider =
        providerSettings provider
        |> Option.map (fun (binary, overrides, _, _) ->
            use deadline =
                CancellationTokenSource.CreateLinkedTokenSource(UnifiedLlm.HttpCancellation.token ())

            deadline.CancelAfter(TimeSpan.FromSeconds(5.0))

            try
                checkSignIn binary overrides deadline.Token
            with :? OperationCanceledException ->
                Error $"{binary} sign-in check timed out or was cancelled.")

    let run (request: Request) : Result<Response, string> =
        match providerSettings request.Provider with
        | None -> Error $"Provider {request.Provider} has no signed-in CLI runner"
        | Some(binary, overrides, arguments, parse) ->
            let outerToken = UnifiedLlm.HttpCancellation.token ()
            use deadline = CancellationTokenSource.CreateLinkedTokenSource(outerToken)
            deadline.CancelAfter(request.Timeout)

            try
                checkSignIn binary overrides deadline.Token
                |> Result.bind (fun () ->
                    let prompt =
                        if request.Access = ReadOnly && binary = "codex" then
                            "Answer the following task with text only. Do not invoke tools.\n\n"
                            + request.Prompt
                        else
                            request.Prompt

                    if binary = "codex" && request.Interactive then
                        let sandbox =
                            match request.Access with
                            | ReadOnly -> "read-only"
                            | WorkspaceWrite -> "workspace-write"
                            | FullAccess -> "danger-full-access"

                        let answer, output, thread =
                            CodexConversation.run
                                request.NodeId
                                request.WorkingDirectory
                                request.Model
                                sandbox
                                request.Instructions
                                request.Effort
                                prompt
                                request.PriorThread
                                request.Persist
                                deadline.Token

                        Ok
                            { Text = answer
                              ToolOutput = output
                              Usage = None
                              ThreadId = Some thread }
                    else
                        execute binary request.WorkingDirectory (arguments request) prompt deadline.Token
                        |> Result.bind (parse request.Model)
                        |> Result.bind (fun response ->
                            if request.Persist && response.ThreadId.IsNone then
                                Error "Provider omitted the requested session ID"
                            else
                                Ok response))
            with
            | :? JsonException -> Error "Invalid provider protocol message"
            | :? IOException as ex -> Error ex.Message
            | :? OperationCanceledException ->
                if outerToken.IsCancellationRequested then
                    Error $"{binary} request was cancelled."
                else
                    Error $"{binary} request timed out."
