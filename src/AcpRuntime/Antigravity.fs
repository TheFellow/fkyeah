namespace AcpRuntime

open System.IO
open System.Text
open System.Text.Json
open JsonRpc

module Antigravity =
    let prompt binary args cwd (model: string) (effort: string) (promptText: string) permissionStrategy token =
        use peer =
            new StdioPeer.Peer(binary, args, cwd, token, removeEnvironment = [ "GEMINI_API_KEY"; "GOOGLE_API_KEY" ])

        let call methodName parameters =
            peer.Call(methodName, parameters, peer.Decline)

        let init =
            call
                "initialize"
                {| protocolVersion = 1
                   clientCapabilities = {| |} |}

        if (StdioPeer.field "protocolVersion" init).ToString() <> "1" then
            raise (IOException("Unsupported ACP protocol version"))

        let session =
            call
                "session/new"
                {| cwd = cwd
                   mcpServers = Array.empty<obj> |}

        let sessionId = StdioPeer.str "sessionId" session

        if sessionId = "" then
            raise (IOException("Missing ACP session ID"))

        let mutable options = StdioPeer.field "configOptions" session

        let current key =
            if options.ValueKind = JsonValueKind.Array then
                options.EnumerateArray()
                |> Seq.tryFind (fun opt -> StdioPeer.str "id" opt = key)
                |> Option.map (StdioPeer.str "currentValue")
                |> Option.defaultValue ""
            else
                ""

        let configure key value =
            if value <> "" && current key <> value then
                let reply =
                    call
                        "session/set_config_option"
                        {| sessionId = sessionId
                           configId = key
                           value = value |}

                options <- StdioPeer.field "configOptions" reply

                if current key <> value then
                    raise (IOException($"Antigravity did not select {key}={value}"))

        configure "model" model
        configure "thought_level" effort
        let answer = StringBuilder()

        let handle message =
            let data = StdioPeer.field "params" message

            match StdioPeer.str "method" message with
            | "session/update" when StdioPeer.str "sessionId" data = sessionId ->
                let update = StdioPeer.field "update" data

                if StdioPeer.str "sessionUpdate" update = "agent_message_chunk" then
                    answer.Append(StdioPeer.field "content" update |> StdioPeer.str "text")
                    |> ignore
            | "session/request_permission" ->
                let options = StdioPeer.field "options" data

                let choice =
                    if
                        permissionStrategy = PermissionStrategy.AutoApprove
                        && options.ValueKind = JsonValueKind.Array
                        && StdioPeer.str "sessionId" data = sessionId
                    then
                        options.EnumerateArray()
                        |> Seq.tryFind (fun o -> StdioPeer.str "kind" o = "allow_once")
                    else
                        None

                let outcome =
                    match choice with
                    | Some opt ->
                        box
                            {| outcome = "selected"
                               optionId = StdioPeer.str "optionId" opt |}
                    | None -> box {| outcome = "cancelled" |}

                peer.Send(
                    {| jsonrpc = "2.0"
                       id = StdioPeer.field "id" message
                       result = {| outcome = outcome |} |}
                )
            | _ -> peer.Decline(message)

        let reply =
            peer.Call(
                "session/prompt",
                {| sessionId = sessionId
                   prompt =
                    [| {| ``type`` = "text"
                          text = promptText |} |] |},
                handle
            )

        let stop = StdioPeer.str "stopReason" reply

        if stop <> "end_turn" then
            raise (IOException($"ACP session stopped with {stop}"))

        sessionId, answer.ToString(), current "model", current "thought_level", stop
