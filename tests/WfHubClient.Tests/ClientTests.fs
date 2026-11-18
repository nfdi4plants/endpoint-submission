module WfHubClient.Tests.ClientTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging
open WfHubClient

let private token = "secret-access-token"

/// Everything a test needs to assert about one request the client sent.
type RecordedRequest =
    { Method: string
      Path: string
      Headers: Map<string, string>
      ContentType: string option
      Body: string
      /// Multipart parts as (field name, filename, content); filename None for plain fields.
      Parts: (string * string option * string) list }

/// A real Kestrel server on a loopback port, because the client's public API takes a base URL.
/// Records every request and answers with whatever `respond` returns for (method, path).
/// `headersFor` adds response headers for a (method, path), such as `Set-Cookie` or `Location`.
type StubServer(respond: string * string -> int * string, ?headersFor: string * string -> (string * string) list) =
    let requests = ConcurrentQueue<RecordedRequest>()

    let app =
        let builder = WebApplication.CreateBuilder()
        builder.Logging.ClearProviders() |> ignore
        let app = builder.Build()
        app.Urls.Add "http://127.0.0.1:0"

        let handler (ctx: HttpContext) : Threading.Tasks.Task =
            task {
                let! parts, body =
                    task {
                        if ctx.Request.HasFormContentType then
                            let! form = ctx.Request.ReadFormAsync()

                            let files =
                                [ for file in form.Files ->
                                      use reader = new StreamReader(file.OpenReadStream())
                                      file.Name, Some file.FileName, reader.ReadToEnd() ]

                            let fields =
                                [ for pair in form do
                                      for value in pair.Value -> pair.Key, None, string value ]

                            return files @ fields, ""
                        else
                            use reader = new StreamReader(ctx.Request.Body)
                            let! body = reader.ReadToEndAsync()
                            return [], body
                    }

                requests.Enqueue
                    { Method = ctx.Request.Method
                      Path = ctx.Request.Path.Value
                      Headers =
                        ctx.Request.Headers
                        |> Seq.map (fun pair -> pair.Key, String.concat "," pair.Value)
                        |> Map.ofSeq
                      ContentType = Option.ofObj ctx.Request.ContentType
                      Body = body
                      Parts = parts }

                let key = ctx.Request.Method, ctx.Request.Path.Value
                let status, responseBody = respond key
                ctx.Response.StatusCode <- status
                ctx.Response.ContentType <- "application/json"

                for name, value in (match headersFor with
                                    | Some f -> f key
                                    | None -> []) do
                    ctx.Response.Headers.[name] <- Microsoft.Extensions.Primitives.StringValues(value)

                do! ctx.Response.WriteAsync responseBody
            }

        RunExtensions.Run(app, RequestDelegate handler)
        app.StartAsync().GetAwaiter().GetResult()
        app

    member _.BaseUrl = app.Urls |> Seq.head
    member _.Requests = requests |> List.ofSeq

    interface IDisposable with
        member _.Dispose() =
            app.StopAsync().GetAwaiter().GetResult()
            (app :> IAsyncDisposable).DisposeAsync().AsTask().Wait()

let private uploadBody =
    """{ "data": { "id": "42", "type": "workflows",
  "attributes": { "title": "My workflow", "latest_version": 1 },
  "links": { "self": "/workflows/42?version=1" } } }"""

let private errorBody status =
    $"""{{ "errors": [ {{ "title": "failure", "detail": "the server said {status}" }} ] }}"""

let private crate = Encoding.UTF8.GetBytes "not-really-a-zip"

/// The JSONAPI body of `GET /workflows/42` for an entry that belongs to the given teams.
let private entryWithTeams (teamIds: string list) =
    let teams =
        teamIds |> List.map (fun id -> $"""{{ "id": "{id}", "type": "projects" }}""") |> String.concat ", "

    $"""{{ "data": {{ "id": "42", "type": "workflows",
  "attributes": {{ "title": "My workflow", "latest_version": 1 }},
  "relationships": {{ "projects": {{ "data": [ {teams} ] }} }} }} }}"""

let private expectError (expected: UploadError -> bool) (work: unit -> 'a) =
    try
        work () |> ignore
        failtest "expected a WorkflowHubException"
    with
    | :? WorkflowHubException as e ->
        Expect.isTrue (expected e.Error) $"unexpected error: %A{e.Error}"
        e
    | :? AggregateException as e ->
        match e.InnerException with
        | :? WorkflowHubException as inner ->
            Expect.isTrue (expected inner.Error) $"unexpected error: %A{inner.Error}"
            inner
        | other -> failtestf "expected a WorkflowHubException, got %s" (other.GetType().Name)

[<Tests>]
let tests =
    testList "client" [
        testCase "uploadCrate sends the exact multipart and applies the private policy" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/workflows" -> 201, uploadBody
                    | "PATCH", "/workflows/42" -> 200, uploadBody
                    | _ -> 404, "")

            let result =
                Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult()

            Expect.equal result.WorkflowId 42 "wrong id"
            Expect.equal result.Url (stub.BaseUrl + "/workflows/42?version=1") "wrong url"
            Expect.equal result.Version 1 "wrong version"
            Expect.equal result.Applied Private "wrong applied visibility"
            Expect.equal result.RawResponse uploadBody "raw response must be verbatim"

            match stub.Requests with
            | [ post; patch ] ->
                Expect.equal post.Method "POST" "wrong method"
                Expect.equal post.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
                Expect.isFalse (post.Headers.ContainsKey "Accept") "the multipart POST must not send Accept"

                Expect.equal
                    (post.Parts |> List.map (fun (name, _, _) -> name) |> List.sort)
                    [ "ro_crate"; "workflow[project_ids][]" ]
                    "wrong multipart field names"

                Expect.contains post.Parts ("ro_crate", Some "ro-crate.zip", "not-really-a-zip") "wrong crate part"
                Expect.contains post.Parts ("workflow[project_ids][]", None, "5") "wrong team part"

                Expect.equal patch.Method "PATCH" "wrong method"
                Expect.equal patch.Path "/workflows/42" "wrong path"
                Expect.equal patch.ContentType (Some "application/vnd.api+json") "wrong content type (no parameters allowed)"
                Expect.equal patch.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
                Expect.stringContains patch.Body "\"no_access\"" "expected the private policy"
                Expect.stringContains patch.Body "\"42\"" "expected the workflow id"
                Expect.equal result.PolicyRequest patch.Body "the result must carry the exact PATCH body that was sent"
                Expect.equal result.PolicyRawResponse uploadBody "the result must carry the raw PATCH response"
            | other -> failtestf "expected POST then PATCH, got %A" (other |> List.map (fun r -> r.Method))

        testCase "uploadCrate PATCHes the download policy for public visibility" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/workflows" -> 201, uploadBody
                    | "PATCH", "/workflows/42" -> 200, uploadBody
                    | _ -> 404, "")

            let result =
                Client.uploadCrate(stub.BaseUrl, token, crate, 5, Public).GetAwaiter().GetResult()

            Expect.equal result.Applied Public "wrong applied visibility"
            let patch = stub.Requests |> List.find (fun r -> r.Method = "PATCH")
            Expect.stringContains patch.Body "\"download\"" "expected the public policy"

        testCase "failing policy PATCH maps to UploadedButPolicyUnset and setVisibility recovers" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/workflows" -> 201, uploadBody
                    | "PATCH", "/workflows/42" -> 500, errorBody 500
                    | _ -> 404, "")

            let unset =
                expectError
                    (function
                     | UploadedButPolicyUnset(42, _) -> true
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.equal unset.RawBody uploadBody "the exception must keep the raw POST response"

            let patch = stub.Requests |> List.find (fun r -> r.Method = "PATCH")
            Expect.equal unset.PolicyRequest patch.Body "the exception must carry the exact PATCH body that was sent"
            Expect.equal unset.PolicyRawBody (errorBody 500) "the exception must carry the raw PATCH response"

            use recovery = new StubServer(function
                | "PATCH", "/workflows/42" -> 200, uploadBody
                | _ -> 404, "")

            Client.setVisibility(recovery.BaseUrl, token, 42, Private).GetAwaiter().GetResult()
            let patch = recovery.Requests |> List.exactlyOne
            Expect.stringContains patch.Body "\"no_access\"" "expected the private policy"

        testCase "setDescription PATCHes the entry with the description body and returns the raw answer" <| fun () ->
            use stub =
                new StubServer(function
                    | "PATCH", "/workflows/42" -> 200, uploadBody
                    | _ -> 404, "")

            let description = "About it\n\n[Open](https://example.org/?id=42)"
            let answer = Client.setDescription(stub.BaseUrl, token, 42, description).GetAwaiter().GetResult()

            Expect.equal answer uploadBody "the raw answer must be returned verbatim"
            let patch = stub.Requests |> List.exactlyOne
            Expect.equal (patch.Method, patch.Path) ("PATCH", "/workflows/42") "wrong request"
            Expect.equal patch.ContentType (Some "application/vnd.api+json") "wrong content type (no parameters allowed)"
            Expect.equal patch.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
            Expect.equal patch.Body (Protocol.descriptionBody 42 description) "the body must be the protocol's description body"

        testCase "getDescription reads the entry's description, None when WorkflowHub sends null" <| fun () ->
            let entry (attributes: string) =
                $"""{{ "data": {{ "id": "42", "type": "workflows", "attributes": {{ {attributes} }} }} }}"""

            for attributes, expected in
                [ "\"title\": \"T\", \"description\": \"About it\"", Some "About it"
                  "\"title\": \"T\", \"description\": null", None ] do
                use stub =
                    new StubServer(function
                        | "GET", "/workflows/42" -> 200, entry attributes
                        | _ -> 404, "")

                let description = Client.getDescription(stub.BaseUrl, token, 42).GetAwaiter().GetResult()
                Expect.equal description expected $"attributes {attributes}"

                let get = stub.Requests |> List.exactlyOne
                Expect.equal get.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
                Expect.equal get.Headers.["Accept"] "application/json" "JSON GETs must ask for JSON"

        testCase "401 and 422 map to Rejected with the JSONAPI detail" <| fun () ->
            for status in [ 401; 422 ] do
                use stub = new StubServer(fun _ -> status, errorBody status)

                expectError
                    (function
                     | Rejected(s, detail) -> s = status && detail.Contains $"the server said {status}"
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())
                |> ignore

        testCase "unreachable host maps to Transport without leaking the token" <| fun () ->
            let e =
                expectError
                    (function
                     | Transport _ -> true
                     | _ -> false)
                    (fun () ->
                        Client.uploadCrate("http://127.0.0.1:1", token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.isFalse (e.Message.Contains token) "the token must not appear in errors"

        testCase "rejection errors do not leak the token" <| fun () ->
            use stub = new StubServer(fun _ -> 401, errorBody 401)

            let e =
                expectError
                    (function
                     | Rejected _ -> true
                     | _ -> false)
                    (fun () -> Client.getCurrentPerson(stub.BaseUrl, token).GetAwaiter().GetResult())

            Expect.isFalse (e.Message.Contains token) "the token must not appear in errors"

        testCase "getCurrentPerson parses id, name and team ids" <| fun () ->
            use stub =
                new StubServer(function
                    | "GET", "/people/current" -> 200, ProtocolTests.personBody
                    | _ -> 404, "")

            let person = Client.getCurrentPerson(stub.BaseUrl, token).GetAwaiter().GetResult()
            Expect.equal person.Id 17 "wrong id"
            Expect.equal person.Name "Ada Lovelace" "wrong name"
            Expect.equal person.TeamIds [ 5; 9 ] "wrong team ids"
            let request = stub.Requests |> List.exactlyOne
            Expect.equal request.Headers.["Accept"] "application/json" "JSON GETs must ask for JSON"

        testCase "listTeams fetches each project of the current person" <| fun () ->
            use stub =
                new StubServer(function
                    | "GET", "/people/current" -> 200, ProtocolTests.personBody
                    | "GET", "/projects/5" ->
                        200, """{ "data": { "id": "5", "attributes": { "title": "Team Five" } } }"""
                    | "GET", "/projects/9" ->
                        200, """{ "data": { "id": "9", "attributes": { "title": "Team Nine" } } }"""
                    | _ -> 404, "")

            let teams = Client.listTeams(stub.BaseUrl, token).GetAwaiter().GetResult()

            Expect.equal
                teams
                [ { Id = 5; Title = "Team Five" }; { Id = 9; Title = "Team Nine" } ]
                "wrong teams"

            Expect.equal
                (stub.Requests |> List.map (fun r -> r.Path))
                [ "/people/current"; "/projects/5"; "/projects/9" ]
                "wrong request sequence"

        testCase "createVersion reads the entry, then posts the crate with the entry's teams and no policy PATCH" <| fun () ->
            let versionBody =
                """{ "data": { "id": "42", "type": "workflows",
  "attributes": { "title": "My workflow", "latest_version": 2, "policy": { "access": "download" } },
  "links": { "self": "/workflows/42?version=2" } } }"""

            use stub =
                new StubServer(function
                    | "GET", "/workflows/42" -> 200, entryWithTeams [ "89"; "90" ]
                    | "POST", "/workflows/42/create_version" -> 200, versionBody
                    | _ -> 404, "")

            let result =
                Client.createVersion(stub.BaseUrl, token, 42, crate).GetAwaiter().GetResult()

            Expect.equal result.Version 2 "wrong version"
            Expect.equal result.Applied Public "expected the entry's exposed policy"
            Expect.equal (result.PolicyRequest, result.PolicyRawResponse) ("", "") "createVersion sends no policy PATCH"

            match stub.Requests with
            | [ get; post ] ->
                Expect.equal (get.Method, get.Path) ("GET", "/workflows/42") "the entry must be read first"
                Expect.equal get.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
                Expect.equal get.Headers.["Accept"] "application/json" "JSON GETs must ask for JSON"

                Expect.equal (post.Method, post.Path) ("POST", "/workflows/42/create_version") "wrong version POST"
                Expect.equal post.Headers.["Authorization"] $"Bearer {token}" "wrong auth header"
                Expect.isFalse (post.Headers.ContainsKey "Accept") "the multipart POST must not send Accept"

                Expect.equal
                    (post.Parts |> List.map (fun (name, _, _) -> name) |> List.sort)
                    [ "ro_crate"; "workflow[project_ids][]"; "workflow[project_ids][]" ]
                    "wrong multipart field names"

                Expect.contains post.Parts ("ro_crate", Some "ro-crate.zip", "not-really-a-zip") "wrong crate part"

                Expect.equal
                    (post.Parts
                     |> List.filter (fun (name, _, _) -> name = "workflow[project_ids][]")
                     |> List.map (fun (_, _, value) -> value)
                     |> List.sort)
                    [ "89"; "90" ]
                    "the version must carry the entry's own teams"
            | other ->
                failtestf "expected GET then POST, got %A" (other |> List.map (fun r -> r.Method, r.Path))

        testCase "createVersion posts nothing when the entry cannot be read" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/workflows/42/create_version" -> 200, ""
                    | _ -> 404, errorBody 404)

            let e =
                expectError
                    (function
                     | Rejected(404, detail) -> detail.Contains "the server said 404"
                     | _ -> false)
                    (fun () -> Client.createVersion(stub.BaseUrl, token, 42, crate).GetAwaiter().GetResult())

            Expect.isFalse (e.Message.Contains token) "the token must not appear in errors"

            Expect.equal
                (stub.Requests |> List.map (fun r -> r.Method, r.Path))
                [ ("GET", "/workflows/42") ]
                "nothing may be posted when the entry cannot be read"

        testCase "createVersion posts nothing when the entry lists no team" <| fun () ->
            let withoutRelationships =
                """{ "data": { "id": "42", "type": "workflows", "attributes": { "title": "My workflow" } } }"""

            for entryBody in [ entryWithTeams []; withoutRelationships ] do
                use stub =
                    new StubServer(function
                        | "GET", "/workflows/42" -> 200, entryBody
                        | "POST", "/workflows/42/create_version" -> 200, ""
                        | _ -> 404, "")

                let e =
                    expectError
                        (function
                         | Transport _ -> true
                         | _ -> false)
                        (fun () -> Client.createVersion(stub.BaseUrl, token, 42, crate).GetAwaiter().GetResult())

                Expect.isFalse (e.Message.Contains token) "the token must not appear in errors"

                Expect.equal
                    (stub.Requests |> List.map (fun r -> r.Method, r.Path))
                    [ ("GET", "/workflows/42") ]
                    "nothing may be posted for an entry without a team"

        testCase "a Rejected error carries the raw response body" <| fun () ->
            use stub = new StubServer(fun _ -> 422, errorBody 422)

            let e =
                expectError
                    (function
                     | Rejected(422, _) -> true
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.equal e.RawBody (errorBody 422) "RawBody must be the response body, verbatim"

        testCase "a success status with an unreadable body is OutcomeUnknown and keeps the body" <| fun () ->
            use stub = new StubServer(fun _ -> 201, "this is not JSON")

            let e =
                expectError
                    (function
                     | OutcomeUnknown _ -> true
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.equal e.RawBody "this is not JSON" "RawBody must be the response body"
            Expect.equal (stub.Requests |> List.length) 1 "no policy PATCH may follow an entry that cannot be identified"

        testCase "a 5xx answer to the crate POST is OutcomeUnknown and keeps the body" <| fun () ->
            use stub = new StubServer(fun _ -> 504, errorBody 504)

            let e =
                expectError
                    (function
                     | OutcomeUnknown detail ->
                         detail.Contains "HTTP 504" && detail.Contains "the server said 504"
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.equal e.RawBody (errorBody 504) "RawBody must be the response body, verbatim"

            Expect.equal
                (stub.Requests |> List.map (fun r -> r.Method))
                [ "POST" ]
                "no policy PATCH may follow an entry that cannot be identified"

        testCase "a 3xx answer to the crate POST is OutcomeUnknown, is not followed and keeps the body" <| fun () ->
            let redirectBody = "<html><body>You are being redirected.</body></html>"

            use stub =
                new StubServer(
                    (fun _ -> 302, redirectBody),
                    headersFor = fun _ -> [ ("Location", "/workflows/42") ]
                )

            let e =
                expectError
                    (function
                     | OutcomeUnknown detail -> detail.Contains "HTTP 302" && detail.Contains "/workflows/42"
                     | _ -> false)
                    (fun () -> Client.uploadCrate(stub.BaseUrl, token, crate, 5, Private).GetAwaiter().GetResult())

            Expect.equal e.RawBody redirectBody "RawBody must be the response body, verbatim"

            Expect.equal
                (stub.Requests |> List.map (fun r -> r.Method))
                [ "POST" ]
                "the redirect must not be followed and no policy PATCH may follow"

        testCase "a 3xx answer to getCurrentPerson is Rejected and is not followed" <| fun () ->
            use stub =
                new StubServer(
                    (fun _ -> 302, ""),
                    headersFor = fun _ -> [ ("Location", "http://127.0.0.1:1/elsewhere") ]
                )

            expectError
                (function
                 | Rejected(302, _) -> true
                 | _ -> false)
                (fun () -> Client.getCurrentPerson(stub.BaseUrl, token).GetAwaiter().GetResult())
            |> ignore

            Expect.equal
                (stub.Requests |> List.map (fun r -> r.Path))
                [ "/people/current" ]
                "the redirect must not be followed"

        testCase "a session cookie from one call is not sent on the next request" <| fun () ->
            use stub =
                new StubServer(
                    (function
                     | "GET", "/people/current" -> 200, ProtocolTests.personBody
                     | "GET", "/projects/5" ->
                         200, """{ "data": { "id": "5", "attributes": { "title": "Team Five" } } }"""
                     | "GET", "/projects/9" ->
                         200, """{ "data": { "id": "9", "attributes": { "title": "Team Nine" } } }"""
                     | _ -> 404, ""),
                    headersFor =
                        function
                        | "GET", "/people/current" -> [ ("Set-Cookie", "_session=abc; path=/") ]
                        | _ -> []
                )

            Client.listTeams(stub.BaseUrl, token).GetAwaiter().GetResult() |> ignore

            match stub.Requests with
            | first :: followUps when not followUps.IsEmpty ->
                Expect.equal first.Path "/people/current" "the cookie is set by the first call"

                for request in followUps do
                    Expect.isFalse
                        (request.Headers |> Map.keys |> Seq.exists (fun name -> name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
                        $"the request to {request.Path} must carry no Cookie header"
            | other -> failtestf "expected several requests, got %d" other.Length

        testCase "a crate POST that outlasts its limit is OutcomeUnknown" <| fun () ->
            use stub =
                new StubServer(fun _ ->
                    Threading.Thread.Sleep 2000
                    201, uploadBody)

            let e =
                expectError
                    (function
                     | OutcomeUnknown _ -> true
                     | _ -> false)
                    (fun () ->
                        let limit = TimeSpan.FromMilliseconds 300.0

                        (Client.uploadCrateWithin limit (stub.BaseUrl, token, crate, 5, Private))
                            .GetAwaiter()
                            .GetResult())

            Expect.equal e.RawBody "" "a timeout has no body"

        testCase "a connection dropped after the crate was sent is OutcomeUnknown" <| fun () ->
            let listener = new TcpListener(IPAddress.Loopback, 0)
            listener.Start()

            try
                let port = (listener.LocalEndpoint :?> IPEndPoint).Port

                let server =
                    Task.Run(fun () ->
                        use accepted = listener.AcceptTcpClient()
                        accepted.GetStream().Read(Array.zeroCreate<byte> 4096, 0, 4096) |> ignore)

                expectError
                    (function
                     | OutcomeUnknown _ -> true
                     | _ -> false)
                    (fun () ->
                        Client.uploadCrate($"http://127.0.0.1:{port}", token, crate, 5, Private).GetAwaiter().GetResult())
                |> ignore

                server.Wait()
            finally
                listener.Stop()

        testCase "exchangeAuthorizationCode posts the PKCE form with Accept json and no client secret" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/oauth/token" ->
                        200, """{ "access_token": "oauth-access-token", "token_type": "Bearer", "scope": "read write" }"""
                    | _ -> 404, "")

            let accessToken =
                Client
                    .exchangeAuthorizationCode(stub.BaseUrl, "public-client", "the-code", "http://localhost:8081/cb", "the-verifier")
                    .GetAwaiter()
                    .GetResult()

            Expect.equal accessToken "oauth-access-token" "wrong token"
            let post = stub.Requests |> List.exactlyOne
            Expect.equal post.Method "POST" "wrong method"
            Expect.equal post.Path "/oauth/token" "wrong path"
            Expect.equal post.Headers.["Accept"] "application/json" "the token endpoint answers 500 without Accept"
            Expect.stringStarts post.ContentType.Value "application/x-www-form-urlencoded" "wrong content type"
            Expect.isFalse (post.Headers.ContainsKey "Authorization") "a public client sends no credentials"

            Expect.equal
                (post.Parts |> List.map (fun (name, _, value) -> name, value) |> List.sort)
                [ "client_id", "public-client"
                  "code", "the-code"
                  "code_verifier", "the-verifier"
                  "grant_type", "authorization_code"
                  "redirect_uri", "http://localhost:8081/cb" ]
                "wrong form fields, and there must be no client_secret"

        testCase "exchangeAuthorizationCode maps a refusal to Rejected with the OAuth error fields only" <| fun () ->
            use stub =
                new StubServer(fun _ ->
                    400,
                    """{ "error": "invalid_grant", "error_description": "The provided authorization grant is invalid.", "echo": "the-code" }""")

            let e =
                expectError
                    (function
                     | Rejected(400, detail) -> detail = "invalid_grant: The provided authorization grant is invalid."
                     | _ -> false)
                    (fun () ->
                        Client
                            .exchangeAuthorizationCode(stub.BaseUrl, "public-client", "the-code", "http://localhost:8081/cb", "the-verifier")
                            .GetAwaiter()
                            .GetResult())

            Expect.equal e.RawBody "" "the raw body is not kept"
            Expect.isFalse (e.Message.Contains "the-code") "the code must not appear in errors"
            Expect.isFalse (e.Message.Contains "the-verifier") "the verifier must not appear in errors"

        testCase "exchangeAuthorizationCode maps a success answer without access_token to Transport" <| fun () ->
            use stub = new StubServer(fun _ -> 200, """{ "token_type": "Bearer" }""")

            expectError
                (function
                 | Transport _ -> true
                 | _ -> false)
                (fun () ->
                    Client
                        .exchangeAuthorizationCode(stub.BaseUrl, "public-client", "the-code", "http://localhost:8081/cb", "the-verifier")
                        .GetAwaiter()
                        .GetResult())
            |> ignore

        testCase "revokeToken posts the token and client id to the revoke route" <| fun () ->
            use stub =
                new StubServer(function
                    | "POST", "/oauth/revoke" -> 200, "{}"
                    | _ -> 404, "")

            Client.revokeToken(stub.BaseUrl, "public-client", "oauth-access-token").GetAwaiter().GetResult()
            let post = stub.Requests |> List.exactlyOne
            Expect.equal post.Headers.["Accept"] "application/json" "wrong Accept header"
            Expect.isFalse (post.Headers.ContainsKey "Authorization") "the token travels in the form only"

            Expect.equal
                (post.Parts |> List.map (fun (name, _, value) -> name, value) |> List.sort)
                [ "client_id", "public-client"; "token", "oauth-access-token" ]
                "wrong form fields"

        testCase "revokeToken maps a refusal to Rejected without a detail" <| fun () ->
            use stub = new StubServer(fun _ -> 400, """{ "error": "invalid_request" }""")

            expectError
                (function
                 | Rejected(400, "") -> true
                 | _ -> false)
                (fun () -> Client.revokeToken(stub.BaseUrl, "public-client", "oauth-access-token").GetAwaiter().GetResult())
            |> ignore

        testCase "authorizeUrl encodes every value and asks for S256" <| fun () ->
            let url =
                WorkflowHubApi.authorizeUrl(
                    "https://dev.workflowhub.eu/",
                    "client id&x",
                    "http://localhost:8081/workflowhub/oauth/callback",
                    "a b&c",
                    "chal-lenge_1"
                )

            Expect.equal
                url
                ("https://dev.workflowhub.eu/oauth/authorize?response_type=code&client_id=client%20id%26x"
                 + "&redirect_uri=http%3A%2F%2Flocalhost%3A8081%2Fworkflowhub%2Foauth%2Fcallback"
                 + "&scope=read%20write&state=a%20b%26c&code_challenge=chal-lenge_1&code_challenge_method=S256")
                "wrong authorize url"
    ]
