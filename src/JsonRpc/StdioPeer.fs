namespace JsonRpc

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Threading

module StdioPeer =
    let field name (value: JsonElement) =
        if value.ValueKind = JsonValueKind.Object then
            match value.TryGetProperty(name: string) with
            | true, item -> item
            | _ -> Unchecked.defaultof<JsonElement>
        else
            Unchecked.defaultof<JsonElement>

    let str name value =
        let item = field name value

        if item.ValueKind = JsonValueKind.String then
            item.GetString()
        else
            ""

    type Peer(binary: string, args: string list, cwd: string, token: CancellationToken, ?removeEnvironment: string list)
        =
        let info =
            ProcessStartInfo(
                binary,
                WorkingDirectory = cwd,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        do
            for arg in args do
                info.ArgumentList.Add(arg)

            for name in defaultArg removeEnvironment [] do
                info.Environment.Remove(name) |> ignore

        let child = Process.Start(info)
        do child.BeginErrorReadLine()
        let mutable nextId = 0

        let writeLock = obj ()

        member _.Send(value: obj) =
            lock writeLock (fun () ->
                child.StandardInput
                    .WriteLineAsync(JsonSerializer.Serialize(value).AsMemory(), token)
                    .GetAwaiter()
                    .GetResult())

        member _.Read() =
            let line =
                child.StandardOutput.ReadLineAsync(token).AsTask().GetAwaiter().GetResult()

            if isNull line then
                raise (IOException($"{binary} closed its protocol stream"))

            use document = JsonDocument.Parse(line)
            document.RootElement.Clone()

        member this.Call(methodName: string, parameters: obj, handle: JsonElement -> unit) =
            nextId <- nextId + 1

            this.Send(
                {| id = nextId
                   jsonrpc = "2.0"
                   method = methodName
                   ``params`` = parameters |}
            )

            let rec receive () =
                let msg = this.Read()
                let id = field "id" msg

                if
                    str "method" msg = ""
                    && id.ValueKind = JsonValueKind.Number
                    && id.GetInt32() = nextId
                then
                    let error = field "error" msg

                    if error.ValueKind = JsonValueKind.Object then
                        let code = field "code" error

                        if (str "message" error).Contains("authentication", StringComparison.OrdinalIgnoreCase) then
                            raise (IOException($"{binary} requires account sign-in"))

                        raise (IOException($"{binary} rejected {methodName} (RPC {code})"))

                    field "result" msg
                else
                    handle msg
                    receive ()

            receive ()

        member this.Decline(msg: JsonElement) =
            let id = field "id" msg

            if id.ValueKind <> JsonValueKind.Undefined && str "method" msg <> "" then
                this.Send(
                    {| jsonrpc = "2.0"
                       id = id
                       error =
                        {| code = -32601
                           message = "Unsupported request" |} |}
                )

        interface IDisposable with
            member _.Dispose() =
                try
                    if not child.HasExited then
                        child.Kill(true)

                    child.WaitForExit()
                finally
                    child.Dispose()
