namespace Attractor

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading
open System.Text.Json
open JsonRpc.StdioPeer

module CodexConversation =
    // The HTTP host sets the run ID inside its execution task. CLI runs have
    // no registered control endpoint. Each parallel stage has its own turn.
    let runId = AsyncLocal<string>()
    let eventSink = AsyncLocal<Action<string>>()

    let private approvals =
        ConcurrentDictionary<string * string * string, JsonElement * (bool -> unit)>()

    let pending run turn =
        approvals.ToArray()
        |> Array.choose (fun entry ->
            let owner, turnId, id = entry.Key

            if owner = run && turnId = turn then
                Some {| id = id; details = fst entry.Value |}
            else
                None)

    let decide run turn id allow =
        match approvals.TryRemove((run, turn, id)) with
        | true, (_, respond) ->
            try
                respond allow
                true
            with
            | :? IOException
            | :? ObjectDisposedException
            | :? OperationCanceledException -> false
        | _ -> false

    let private active =
        ConcurrentDictionary<string * string, string * (string option -> unit)>()

    let turns run =
        active.ToArray()
        |> Array.choose (fun entry ->
            let owner, turn = entry.Key

            if owner = run then
                Some
                    {| turnId = turn
                       node = fst entry.Value |}
            else
                None)

    let control run turn input =
        match active.TryGetValue((run, turn)) with
        | true, (_, send) ->
            try
                send input
                true
            with
            | :? IOException
            | :? ObjectDisposedException
            | :? OperationCanceledException -> false
        | _ -> false

    let run node cwd model sandbox instructions effort prompt prior persist token =
        use peer =
            new Peer(
                "codex",
                [ "app-server"
                  "--forced-login-method"
                  "chatgpt"
                  "-c"
                  "mcp_servers={}"
                  "-c"
                  "web_search=\"disabled\""
                  "-c"
                  "sandbox_workspace_write.network_access=false" ],
                cwd,
                token
            )

        peer.Call("initialize", {| clientInfo = {| name = "fkyeah"; version = "1" |} |}, peer.Decline)
        |> ignore

        peer.Send({| method = "initialized" |})
        let settings = Dictionary<string, obj>()
        settings["cwd"] <- Path.GetFullPath(cwd)
        settings["model"] <- model
        settings["modelProvider"] <- "openai"
        let owner = runId.Value

        let manualApprovals =
            not (String.IsNullOrEmpty(owner)) && sandbox = "workspace-write"

        settings["approvalPolicy"] <- if manualApprovals then "on-request" else "never"

        if manualApprovals then
            settings["approvalsReviewer"] <- "user"

        settings["sandbox"] <- sandbox

        if not (String.IsNullOrWhiteSpace(instructions)) then
            settings["developerInstructions"] <- instructions

        let methodName =
            match prior with
            | Some id ->
                settings["threadId"] <- id
                "thread/resume"
            | None ->
                settings["ephemeral"] <- not persist
                "thread/start"

        let thread =
            peer.Call(methodName, settings, peer.Decline) |> field "thread" |> str "id"

        if thread = "" then
            raise (IOException("Missing Codex thread ID"))

        let input (message: string) =
            [| {| ``type`` = "text"; text = message |} |]

        let parameters = Dictionary<string, obj>()
        parameters["input"] <- input prompt
        parameters["threadId"] <- thread

        if effort <> "" then
            parameters["effort"] <- effort

        let mutable answer = ""
        let commands = ResizeArray<string>()
        let mutable status = ""
        let mutable turn = ""

        let observe message =
            let data = field "params" message

            if str "threadId" data = thread then
                match str "method" message with
                | "item/completed" ->
                    let item = field "item" data

                    match str "type" item with
                    | "agentMessage" -> answer <- str "text" item
                    | "commandExecution" -> commands.Add(str "aggregatedOutput" item)
                    | _ -> ()
                | "turn/completed" ->
                    let result = field "turn" data

                    if turn = "" || str "id" result = turn then
                        status <- str "status" result
                | _ -> ()

            let methodName = str "method" message
            let sink = eventSink.Value

            if not (isNull sink) && str "threadId" data = thread && methodName <> "" then
                sink.Invoke(
                    JsonSerializer.Serialize(
                        {| kind = "CodexEvent"
                           node = node
                           method = methodName
                           data = data |}
                    )
                )

            if
                manualApprovals
                && str "threadId" data = thread
                && (methodName = "item/commandExecution/requestApproval"
                    || methodName = "item/fileChange/requestApproval")
            then
                let requestId = field "id" message

                let respond allow =
                    peer.Send(
                        {| id = requestId
                           result = {| decision = if allow then "accept" else "decline" |} |}
                    )

                approvals[(owner, str "turnId" data, requestId.ToString())] <- data, respond
            else
                peer.Decline(message)

        turn <- peer.Call("turn/start", parameters, observe) |> field "turn" |> str "id"

        if turn = "" then
            raise (IOException("Missing Codex turn ID"))

        let key = owner, turn

        let send =
            function
            | Some message ->
                peer.Send(
                    {| id = Guid.NewGuid().ToString("N")
                       method = "turn/steer"
                       ``params`` =
                        {| threadId = thread
                           expectedTurnId = turn
                           input = input message |} |}
                )
            | None ->
                peer.Send(
                    {| id = Guid.NewGuid().ToString("N")
                       method = "turn/interrupt"
                       ``params`` = {| threadId = thread; turnId = turn |} |}
                )

        try
            if not (String.IsNullOrEmpty(owner)) then
                active[key] <- node, send

            while status = "" do
                observe (peer.Read())

            if status <> "completed" || String.IsNullOrWhiteSpace(answer) then
                raise (IOException($"Codex turn ended with status {status}"))

            answer, String.concat "\n" commands, thread
        finally
            if not (String.IsNullOrEmpty(owner)) then
                active.TryRemove(key) |> ignore

                for key in approvals.Keys do
                    let run, candidate, _ = key

                    if run = owner && candidate = turn then
                        approvals.TryRemove(key) |> ignore
