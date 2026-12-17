module WfHubClient.Tests.PackTests

open System
open System.IO
open System.IO.Compression
open System.Text.Json
open Expecto
open WfHubClient
open WfHubClient.Tests.FixtureArc

let private packFixture (fixture: Fixture) =
    use written = write fixture
    Pack.pack written.Directory

let private item identifier (result: PackResult) =
    match result.Items |> List.tryFind (fun i -> i.Identifier = identifier) with
    | Some found -> found
    | None -> failtestf "no packed item '%s' in %A" identifier (result.Items |> List.map (fun i -> i.Identifier))

let private expectUploadable (packedItem: PackedItem) =
    match packedItem.Status with
    | Uploadable _ -> ()
    | other -> failtestf "expected '%s' to be Uploadable, got %A" packedItem.Identifier other

let private expectNotReady (packedItem: PackedItem) =
    match packedItem.Status with
    | NotReady _ -> ()
    | other -> failtestf "expected '%s' to be NotReady, got %A" packedItem.Identifier other

let private crateBytes (packedItem: PackedItem) =
    match packedItem.Status with
    | Uploadable(bytes, size, _) ->
        Expect.equal size (int64 bytes.Length) "reported size does not match the crate bytes"
        bytes
    | other -> failtestf "expected '%s' to be Uploadable, got %A" packedItem.Identifier other

let private withZip (packedItem: PackedItem) (check: ZipArchive -> unit) =
    use stream = new MemoryStream(crateBytes packedItem)
    use zip = new ZipArchive(stream, ZipArchiveMode.Read)
    check zip

/// JSON-LD properties hold a single object when there is one value and an array otherwise.
let private asList (element: JsonElement) =
    match element.ValueKind with
    | JsonValueKind.Array -> element.EnumerateArray() |> Seq.toList
    | _ -> [ element ]

let private entryText (zip: ZipArchive) (name: string) =
    match zip.GetEntry name with
    | null -> failtestf "zip has no entry '%s'" name
    | entry ->
        use reader = new StreamReader(entry.Open())
        reader.ReadToEnd()

/// Every fixture with the status each of its items must reach (true = Uploadable,
/// false = NotReady).
let private statusCases =
    [ "valid ARC", Fixtures.validArc, [ "MyWorkflow", true; "MyRun", true ]
      "no title", Fixtures.noTitleWorkflow, [ "MyWorkflow", false; "MyRun", true ]
      "empty title", Fixtures.emptyTitleWorkflow, [ "MyWorkflow", false; "MyRun", true ]
      "title over 255 characters", Fixtures.title256Chars, [ "MyWorkflow", false; "MyRun", true ]
      "no description", Fixtures.noDescriptionWorkflow, [ "MyWorkflow", false; "MyRun", true ]
      "no contact", Fixtures.noContact, [ "MyWorkflow", false; "MyRun", true ]
      "contact without first name", Fixtures.contactWithoutFirstName, [ "MyWorkflow", false; "MyRun", true ]
      "no CWL file", Fixtures.noCwlFileWorkflow, [ "MyWorkflow", false; "MyRun", true ]
      "no URI", Fixtures.noUri, [ "MyWorkflow", false; "MyRun", true ]
      "no version", Fixtures.noVersion, [ "MyWorkflow", false; "MyRun", true ]
      "unnamed component type", Fixtures.unnamedComponentType, [ "MyWorkflow", false; "MyRun", true ]
      "unassigned CWL input", Fixtures.unassignedCwlInput, [ "MyWorkflow", true; "MyRun", false ]
      "mistyped CWL input", Fixtures.mistypedCwlInput, [ "MyWorkflow", true; "MyRun", false ]
      "optional File input with a valid value", Fixtures.optionalFileInput, [ "MyWorkflow", true; "MyRun", true ]
      "CWL input with a default and no value", Fixtures.defaultedInput, [ "MyWorkflow", true; "MyRun", true ]
      "optional CWL input without value or default", Fixtures.optionalUnassignedInput, [ "MyWorkflow", true; "MyRun", true ]
      "mistyped CWL default", Fixtures.mistypedDefault, [ "MyWorkflow", true; "MyRun", false ]
      "no process table", Fixtures.noProcessTable, [ "MyWorkflow", true; "MyRun", false ]
      "blank input cell", Fixtures.blankInputCell, [ "MyWorkflow", true; "MyRun", false ]
      "no output column", Fixtures.noOutputColumn, [ "MyWorkflow", true; "MyRun", false ]
      "multiple failures", Fixtures.multipleFailuresWorkflow, [ "MyWorkflow", false; "MyRun", true ]
      "no license", Fixtures.noLicense, [ "MyWorkflow", false; "MyRun", false ]
      "empty license", Fixtures.emptyLicense, [ "MyWorkflow", false; "MyRun", false ]
      "LFS pointer data file", Fixtures.lfsPointerDataFile, [ "MyWorkflow", true; "MyRun", true ]
      "mixed ARC", Fixtures.mixedArc, [ "MyWorkflow", true; "SecondWorkflow", false; "MyRun", true ] ]

// ARC loading and writing misbehave under concurrent use, so these run sequenced.
[<Tests>]
let tests =
    testSequenced <| testList "pack" [
        testList "statuses" [
            for name, fixture, expectations in statusCases ->
                testCase name <| fun () ->
                    let result = packFixture (fixture ())
                    Expect.isNone result.ArcLoadError "unexpected ARC load error"
                    Expect.hasLength result.Items expectations.Length "unexpected item count"

                    for identifier, uploadable in expectations do
                        let packedItem = item identifier result

                        if uploadable then
                            expectUploadable packedItem
                        else
                            expectNotReady packedItem
        ]

        testCase "packed items carry kind, title and description" <| fun () ->
            let result = packFixture (Fixtures.validArc ())
            let workflow = item "MyWorkflow" result
            Expect.equal workflow.Kind ItemKind.Workflow "wrong kind"
            Expect.equal workflow.Title (Some "My workflow") "wrong title"
            Expect.equal workflow.Description (Some "A workflow that does things.") "wrong description"
            let run = item "MyRun" result
            Expect.equal run.Kind ItemKind.Run "wrong kind"
            Expect.equal run.Title (Some "My run") "wrong title"

        testList "license identification" [
            // WorkflowHub reads a crate's license from this id, and only when it is an SPDX url.
            let licenseIdOf (packedItem: PackedItem) =
                use stream = new MemoryStream(crateBytes packedItem)
                use zip = new ZipArchive(stream, ZipArchiveMode.Read)
                use document = JsonDocument.Parse(entryText zip "ro-crate-metadata.json")

                let root =
                    document.RootElement.GetProperty("@graph").EnumerateArray()
                    |> Seq.find (fun e -> e.GetProperty("@id").GetString() = "./")

                match root.TryGetProperty "license" with
                | true, license -> Some(license.GetProperty("@id").GetString())
                | _ -> None

            testCase "a recognized license is identified by its SPDX url" <| fun () ->
                let mit =
                    "MIT License\n\nCopyright (c) 2026 Somebody\n\nPermission is hereby granted, free of charge, to any person obtaining a copy of this software."

                let result = packFixture { Fixtures.validArc () with License = Some mit }
                Expect.equal result.LicenseSpdxId (Some "MIT") "expected the MIT identifier"

                Expect.equal
                    (licenseIdOf (item "MyWorkflow" result))
                    (Some "https://spdx.org/licenses/MIT")
                    "expected the SPDX url as the crate's license id"

            testCase "an unrecognized license stays unidentified" <| fun () ->
                let result = packFixture (Fixtures.validArc ())
                Expect.isNone result.LicenseSpdxId "expected no identifier"
                Expect.isSome result.License "the license text is still surfaced"

                Expect.equal
                    (licenseIdOf (item "MyWorkflow" result))
                    (Some "LICENSE")
                    "expected the ARC's own license path as the crate's license id"

            testCase "an ARC without a license has no identifier" <| fun () ->
                let result = packFixture (Fixtures.noLicense ())
                Expect.isNone result.LicenseSpdxId "expected no identifier"
                Expect.isNone result.License "expected no license"
        ]

        testCase "license content is surfaced" <| fun () ->
            Expect.equal (packFixture (Fixtures.validArc ())).License (Some licenseText) "expected the license text"
            Expect.isNone (packFixture (Fixtures.noLicense ())).License "expected no license"

            match (packFixture (Fixtures.emptyLicense ())).License with
            | Some content -> Expect.equal (content.Trim()) "" "expected empty license content"
            | None -> failtest "expected an empty license to still be surfaced"

        testCase "not-ready reasons are the readiness failures" <| fun () ->
            let result = packFixture (Fixtures.multipleFailuresWorkflow ())

            match (item "MyWorkflow" result).Status with
            | NotReady failures ->
                Expect.hasLength failures 2 "expected both failures"
            | other -> failtestf "expected NotReady, got %A" other

        testCase "unloadable ARC reports a load error" <| fun () ->
            let dir = Path.Combine(AppContext.BaseDirectory, "fixture-tmp", Guid.NewGuid().ToString "N")
            Directory.CreateDirectory dir |> ignore

            try
                File.WriteAllText(Path.Combine(dir, "isa.investigation.xlsx"), "not a spreadsheet")
                let result = Pack.pack dir
                Expect.isSome result.ArcLoadError "expected a load error"
                Expect.isEmpty result.Items "expected no items"
            finally
                Directory.Delete(dir, true)

        testList "zip assembly" [
            let crate (ids: string list) =
                let parts = ids |> List.map (fun id -> "{\"@id\":\"" + id + "\"}") |> String.concat ","
                "{\"@graph\":[{\"@id\":\"./\",\"hasPart\":[" + parts + "]}]}"

            let withArc (files: string list) (body: string -> unit) =
                let dir = Path.Combine(AppContext.BaseDirectory, "fixture-tmp", Guid.NewGuid().ToString "N")

                try
                    for file in files do
                        let path = Path.Combine(dir, file)
                        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
                        File.WriteAllText(path, file)

                    body dir
                finally
                    Directory.Delete(dir, true)

            let assembled dir ids =
                let json = crate ids
                Pack.assembleZip dir json (Pack.referencedFiles json)

            let entryNames dir ids =
                match assembled dir ids with
                | Ok(bytes, _) ->
                    use zip = new ZipArchive(new MemoryStream(bytes))
                    zip.Entries |> Seq.map (fun e -> e.FullName) |> Seq.toList
                | Error message -> failtest message

            testCase "./-prefixed ids become entries without the prefix" <| fun () ->
                withArc [ "a/b.csv" ] (fun dir ->
                    Expect.equal (entryNames dir [ "./a/b.csv" ]) [ "a/b.csv"; "ro-crate-metadata.json" ] "entries")

            testCase "a directory id becomes entries for every file below it" <| fun () ->
                withArc [ "d/one.csv"; "d/sub/two.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "./d" ])
                        [ "d/one.csv"; "d/sub/two.csv"; "ro-crate-metadata.json" ]
                        "entries")

            testCase "a missing id gives an error naming it" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    match assembled dir [ "./a.csv"; "./gone.csv" ] with
                    | Error message -> Expect.stringContains message "gone.csv" "expected the missing path"
                    | Ok _ -> failtest "expected an error")

            testCase "files above the raw size limit fail before any file is read" <| fun () ->
                // The files hold their own names, so "a.csv" has 5 bytes, "d/b.csv" has 7 and the sum is 12.
                withArc [ "a.csv"; "d/b.csv" ] (fun dir ->
                    let json = crate [ "./a.csv"; "./d" ]
                    let limited limit = Pack.assembleZipWithLimit limit dir json (Pack.referencedFiles json)

                    do
                        // An exclusive lock makes any read of a.csv throw, so an Error proves that the
                        // size check ran first.
                        use _locked = new FileStream(Path.Combine(dir, "a.csv"), FileMode.Open, FileAccess.Read, FileShare.None)

                        match limited 11L with
                        | Error _ -> ()
                        | Ok _ -> failtest "expected an error for a sum of 12 bytes and a limit of 11"

                    match limited 12L with
                    | Ok _ -> ()
                    | Error message -> failtestf "a sum equal to the limit must pass, got: %s" message)

            testCase "the size message counts decimal megabytes, a sum up and a limit down" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    File.WriteAllBytes(Path.Combine(dir, "a.csv"), Array.zeroCreate 1_500_001)
                    let json = crate [ "./a.csv" ]

                    match Pack.assembleZipWithLimit 1_500_000L dir json (Pack.referencedFiles json) with
                    | Error message ->
                        Expect.stringContains message "add up to 2 MB" "a sum of 1.500001 MB rounds up"
                        Expect.stringContains message "at most 1 MB" "a limit of 1.5 MB rounds down"
                    | Ok _ -> failtest "expected an error for a sum of 1,500,001 bytes and a limit of 1,500,000")

            testCase "fragment and URL ids produce no entries" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "#frag"; "https://example.org/x"; "./a.csv" ])
                        [ "a.csv"; "ro-crate-metadata.json" ]
                        "entries")

            testCase "a file reached directly and through its folder appears once" <| fun () ->
                withArc [ "x/a.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "x/a.csv"; "./x/a.csv"; "./x" ])
                        [ "ro-crate-metadata.json"; "x/a.csv" ]
                        "entries")

            testCase "ids escaping the ARC root give an error naming them" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    let name = Guid.NewGuid().ToString "N" + "-outside"
                    let outside = Path.Combine(dir, "..", name)
                    Directory.CreateDirectory outside |> ignore

                    try
                        let secret = Path.Combine(outside, "secret.csv")
                        File.WriteAllText(secret, "secret")
                        let absolute = Path.GetFullPath(secret).Replace('\\', '/')

                        for id in [ $"../{name}/secret.csv"; absolute; "%2E%2E/" + name + "/secret.csv" ] do
                            match assembled dir [ id ] with
                            | Error message -> Expect.stringContains message id "expected the escaping path"
                            | Ok _ -> failtestf "expected an error for %s" id
                    finally
                        Directory.Delete(outside, true))

            testCase ".git is rejected as an id and skipped inside a folder" <| fun () ->
                withArc [ ".git/config"; "d/a.csv"; "d/.git/x" ] (fun dir ->
                    for id in [ "./.git"; "./.git/config" ] do
                        match assembled dir [ id ] with
                        | Error message -> Expect.stringContains message (id.Substring 2) "expected the .git path"
                        | Ok _ -> failtestf "expected an error for %s" id

                    Expect.equal (entryNames dir [ "./d" ]) [ "d/a.csv"; "ro-crate-metadata.json" ] "entries")

            testCase "ids naming the root give an error" <| fun () ->
                withArc [ "d/a.csv" ] (fun dir ->
                    for id in [ "./d/../"; "d/.." ] do
                        match assembled dir [ id ] with
                        | Error message -> Expect.stringContains message (id.TrimStart('.', '/')) "expected the root path"
                        | Ok _ -> failtestf "expected an error for %s" id)

            testCase "a raw file name with a percent sign is found" <| fun () ->
                withArc [ "50%25.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "./50%25.csv" ])
                        [ "50%25.csv"; "ro-crate-metadata.json" ]
                        "entries")

            testCase "a metadata file on disk never replaces the crate metadata entry" <| fun () ->
                withArc [ "ro-crate-metadata.json"; "d/ro-crate-metadata.json" ] (fun dir ->
                    let ids = [ "./d"; "./d/../ro-crate-metadata.json" ]

                    match assembled dir ids with
                    | Ok(bytes, _) ->
                        use zip = new ZipArchive(new MemoryStream(bytes))
                        let names = zip.Entries |> Seq.map (fun e -> e.FullName) |> Seq.toList
                        Expect.equal names [ "d/ro-crate-metadata.json"; "ro-crate-metadata.json" ] "entries"
                        use reader = new StreamReader((zip.GetEntry "ro-crate-metadata.json").Open())
                        Expect.equal (reader.ReadToEnd()) (crate ids) "expected the crate JSON at the root"
                    | Error message -> failtest message)

            testCase "ids with a colon are rejected" <| fun () ->
                withArc [ ".git/config"; "a.csv" ] (fun dir ->
                    for id in [ "./.git::$INDEX_ALLOCATION/config"; "./a.csv:stream" ] do
                        match assembled dir [ id ] with
                        | Error message -> Expect.stringContains message (id.Substring 2) "expected the colon path"
                        | Ok _ -> failtestf "expected an error for %s" id)

            testCase "root and metadata ids produce no extra entries" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "."; "./"; "./ro-crate-metadata.json" ])
                        [ "ro-crate-metadata.json" ]
                        "entries")

            testCase "URI scheme ids produce no entries and no error" <| fun () ->
                withArc [ "a.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "doi:10.1000/x"; "urn:uuid:1234"; "mailto:a@b.c" ])
                        [ "ro-crate-metadata.json" ]
                        "entries")

            testCase "a percent-encoded id maps to the decoded file name" <| fun () ->
                withArc [ "a b.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "./a%20b.csv" ])
                        [ "a b.csv"; "ro-crate-metadata.json" ]
                        "entries")

            testCase "non-canonical ids collapse to one canonical entry" <| fun () ->
                withArc [ "x/a.csv" ] (fun dir ->
                    Expect.equal
                        (entryNames dir [ "x//a.csv"; "x/sub/../a.csv"; "./x" ])
                        [ "ro-crate-metadata.json"; "x/a.csv" ]
                        "entries")

            testCase "a link is not followed and rejects its folder" <| fun () ->
                withArc [ "keep.csv"; "outer/inside.csv" ] (fun dir ->
                    let target = Path.Combine(dir, "..", Guid.NewGuid().ToString "N")
                    Directory.CreateDirectory target |> ignore
                    File.WriteAllText(Path.Combine(target, "secret.csv"), "secret")
                    let link = Path.Combine(dir, "outer", "link")

                    try
                        if OperatingSystem.IsWindows() then
                            use proc =
                                System.Diagnostics.Process.Start(
                                    "cmd",
                                    $"/c mklink /J \"{link}\" \"{Path.GetFullPath target}\""
                                )

                            proc.WaitForExit()
                            Expect.equal proc.ExitCode 0 "mklink failed"
                        else
                            Directory.CreateSymbolicLink(link, Path.GetFullPath target) |> ignore

                        match assembled dir [ "./outer/link" ] with
                        | Error message -> Expect.stringContains message "outer/link" "expected the link path"
                        | Ok _ -> failtest "expected an error for the link"

                        match assembled dir [ "./outer" ] with
                        | Error message -> Expect.stringContains message "outer" "expected the folder path"
                        | Ok _ -> failtest "expected an error for the folder containing a link"
                    finally
                        if Directory.Exists link then
                            Directory.Delete link

                        Directory.Delete(target, true))
        ]

        testList "crate zips" [
            let ga = "workflows/MyWorkflow/workflow.ga"
            let cwl = "workflows/MyWorkflow/workflow.cwl"
            let tool = "workflows/MyWorkflow/tool.cwl"
            let galaxy = """{"a_galaxy_workflow":"true","name":"My workflow","steps":{}}"""
            let galaxyLanguage = "https://w3id.org/workflowhub/workflow-ro-crate#galaxy"
            let id (node: JsonElement) = node.GetProperty("@id").GetString()
            let types (node: JsonElement) = node.GetProperty "@type" |> asList |> List.map _.GetString()

            let entity graph key =
                match graph |> List.filter (fun e -> id e = key) with
                | [ node ] -> node
                | matches -> failtestf "expected one entity '%s', found %d" key matches.Length

            let withWorkflow fixture check =
                withZip (item "MyWorkflow" (packFixture fixture)) (fun zip ->
                    use document = JsonDocument.Parse(entryText zip "ro-crate-metadata.json")
                    let graph = document.RootElement.GetProperty("@graph").EnumerateArray() |> Seq.toList
                    let root = entity graph "./"
                    let parts = root.GetProperty "hasPart" |> asList |> List.map id
                    let files = fixture.ExtraFiles |> List.filter (fun (path, _) -> path.StartsWith "workflows/")
                    let paths = files |> List.map fst |> List.sort
                    let entries = zip.Entries |> Seq.map _.FullName |> Seq.filter (fun name -> name.StartsWith "workflows/")
                    Expect.equal (entries |> Seq.sort |> Seq.toList) paths "workflow files exactly once"
                    Expect.equal (List.sort parts) (paths |> List.map ((+) "./")) "workflow parts exactly once"

                    for path, content in files do
                        Expect.equal (entryText zip path) content $"original contents of {path}"

                    let description = entity graph ("./" + cwl)
                    Expect.equal
                        (id (description.GetProperty "programmingLanguage"))
                        "https://w3id.org/workflowhub/workflow-ro-crate#cwl"
                        "CWL language"

                    for property in [ "input"; "output"; "hasPart" ] do
                        description.GetProperty property |> id |> entity graph |> ignore

                    check graph (id (root.GetProperty "mainEntity")))

            let checkGalaxy source graph main =
                Expect.equal main ("./" + ga) "Galaxy is main"
                let workflow = entity graph main
                Expect.containsAll (types workflow) [ "File"; "SoftwareSourceCode"; "ComputationalWorkflow" ] "GA types"
                for key, expected in
                    [ "name", "My workflow"
                      "description", "A workflow that does things."
                      "version", "1.0.0"
                      "url", "https://git.example.org/my/repo" ] do
                    Expect.equal (workflow.GetProperty(key).GetString()) expected $"Galaxy workflow {key}"

                let original = entity graph ("./" + source)
                for key in [ "input"; "output" ] do
                    let parameter = id (workflow.GetProperty key)
                    Expect.equal parameter (id (original.GetProperty key)) $"shared {key}"
                    Expect.contains (types (entity graph parameter)) "FormalParameter" $"resolved {key}"

                if source = cwl then
                    for key in [ "creator"; "dateCreated"; "sdPublisher" ] do
                        Expect.equal (workflow.GetProperty(key).GetRawText()) (original.GetProperty(key).GetRawText()) key
                else
                    Expect.isFalse (workflow.TryGetProperty("creator") |> fst) "run performer is not the workflow creator"

                let subject = id (workflow.GetProperty "subjectOf")
                Expect.equal subject ("./" + cwl) "CWL describes Galaxy"
                Expect.contains (types (entity graph subject)) "HowTo" "CWL description type"
                Expect.equal (id (workflow.GetProperty "programmingLanguage")) galaxyLanguage "Galaxy language"
                let language = entity graph galaxyLanguage
                Expect.equal (types language) [ "ComputerLanguage" ] "language type"
                Expect.equal (language.GetProperty("name").GetString()) "Galaxy" "language name"

                for property in [ "identifier"; "url" ] do
                    Expect.equal (id (language.GetProperty property)) "https://galaxyproject.org/" property

            testCase "Galaxy is main alongside executable CWL and its tool" <| fun () ->
                let fixture = Fixtures.validArc ()
                withWorkflow { fixture with ExtraFiles = (ga, galaxy) :: fixture.ExtraFiles } (checkGalaxy cwl)

            testCase "Galaxy is main alongside abstract CWL without a tool file" <| fun () ->
                let abstractCwl = """cwlVersion: v1.2
class: Workflow
inputs:
  input_file: File
outputs:
  result:
    type: File
    outputSource: step1/result
steps:
  step1:
    run:
      class: Operation
      inputs:
        input_file: File
      outputs:
        result: File
    in:
      input_file: input_file
    out: [result]
"""
                let fixture = { Fixtures.validArc () with ExtraFiles = [ ga, galaxy; cwl, abstractCwl ] }
                withWorkflow fixture (checkGalaxy cwl)

            testCase "without workflow.ga the original CWL remains main with its tool" <| fun () ->
                withWorkflow (Fixtures.validArc ()) (fun graph main ->
                    Expect.equal main ("./" + cwl) "CWL is main"
                    entity graph ("./" + tool) |> ignore
                    let ids = graph |> List.map id
                    Expect.isFalse (List.contains ("./" + ga) ids) "no Galaxy workflow"
                    Expect.isFalse (List.contains galaxyLanguage ids) "no Galaxy language")

            let runPath = "runs/MyRun/run.cwl"
            let wrapper = Cwl.workflowCwl.Replace("run: tool.cwl", "run: ../../" + cwl)

            let withRun runCwl extras check =
                let fixture = Fixtures.validArc ()
                let files = fixture.ExtraFiles |> List.filter (fun (path, _) -> path <> runPath)
                let result = packFixture { fixture with ExtraFiles = (runPath, runCwl) :: extras @ files }

                withZip (item "MyRun" result) (fun zip ->
                    Expect.equal (entryText zip runPath) runCwl "original run wrapper"
                    use document = JsonDocument.Parse(entryText zip "ro-crate-metadata.json")
                    let graph = document.RootElement.GetProperty("@graph").EnumerateArray() |> Seq.toList
                    let main = id ((entity graph "./").GetProperty "mainEntity")
                    let actions = graph |> List.filter (fun e -> List.contains "CreateAction" (types e))
                    Expect.isNonEmpty actions "run invocations"

                    for action in actions do
                        Expect.equal (id (action.GetProperty "instrument")) main "invocation uses the main workflow"

                    check zip graph main)

            testCase "a single workflow step promotes its Galaxy sibling in the run crate" <| fun () ->
                withRun wrapper [ ga, galaxy ] (fun zip graph main ->
                    checkGalaxy runPath graph main
                    Expect.equal (entryText zip ga) galaxy "original Galaxy workflow"
                    Expect.equal (entryText zip cwl) Cwl.workflowCwl "original workflow CWL"
                    Expect.equal (entryText zip tool) Cwl.toolCwl "CWL dependency"
                    Expect.equal (entryText zip "assays/MyAssay/dataset/data.csv") "a,b\n1,2\n" "run input"
                    Expect.equal (entryText zip "runs/MyRun/result.csv") "c\n3\n" "run output")

            testCase "a renamed run output stays on the wrapper" <| fun () ->
                let renamed = wrapper.Replace("  result:", "  wrapper_result:")
                withRun renamed [ ga, galaxy ] (fun _ graph main ->
                    Expect.equal main ("./" + ga) "Galaxy is main"
                    let workflow = entity graph main
                    let run = entity graph ("./" + runPath)
                    Expect.equal (id (workflow.GetProperty "input")) (id (run.GetProperty "input")) "shared input"
                    Expect.isTrue (run.TryGetProperty("output") |> fst) "wrapper retains its output"
                    Expect.isFalse (workflow.TryGetProperty("output") |> fst) "no renamed output on Galaxy")

            let checkCwlRun (zip: ZipArchive) graph main =
                Expect.equal main ("./" + runPath) "run.cwl stays main"
                Expect.isNull (zip.GetEntry ga) "no Galaxy file"
                Expect.isFalse (graph |> List.exists (fun e -> id e = galaxyLanguage)) "no Galaxy language"

            testCase "a run needs an exact Galaxy sibling of the referenced workflow" <| fun () ->
                withRun wrapper [ "workflows/MyWorkflow/Workflow.ga", galaxy ] checkCwlRun

            testCase "two steps calling the same Galaxy workflow keep the CWL run" <| fun () ->
                let second = wrapper.Substring(wrapper.IndexOf("  step1:", StringComparison.Ordinal))
                withRun (wrapper + second.Replace("step1:", "step2:")) [ ga, galaxy ] checkCwlRun

            testCase "a command line run does not promote a workflow listed in its metadata" <| fun () ->
                withRun Cwl.runCwl [ ga, galaxy ] checkCwlRun

            testCase "metadata parses and required entries exist" <| fun () ->
                let result = packFixture (Fixtures.validArc ())

                for identifier in [ "MyWorkflow"; "MyRun" ] do
                    withZip (item identifier result) (fun zip ->
                        let metadata = entryText zip "ro-crate-metadata.json"
                        use document = JsonDocument.Parse metadata
                        let graph = document.RootElement.GetProperty("@graph").EnumerateArray() |> Seq.toList

                        let entity id =
                            graph
                            |> List.tryFind (fun e ->
                                match e.TryGetProperty "@id" with
                                | true, v -> v.GetString() = id
                                | _ -> false)
                            |> Option.defaultWith (fun () -> failtestf "crate has no entity '%s'" id)

                        let descriptor = entity "ro-crate-metadata.json"

                        let conformsTo =
                            descriptor.GetProperty "conformsTo"
                            |> asList
                            |> List.map (fun c -> c.GetProperty("@id").GetString())

                        Expect.contains
                            conformsTo
                            "https://w3id.org/workflowhub/workflow-ro-crate/1.0"
                            "expected the Workflow RO-Crate 1.0 profile"

                        // A crate id `./x` names the zip entry `x`.
                        let entryFor (id: string) =
                            zip.GetEntry(if id.StartsWith "./" then id.Substring 2 else id)

                        let root = entity "./"
                        let mainEntity = root.GetProperty("mainEntity").GetProperty("@id").GetString()
                        Expect.isNotNull (box (entryFor mainEntity)) $"mainEntity '{mainEntity}' not in zip"

                        let parts =
                            root.GetProperty "hasPart"
                            |> asList
                            |> List.map (fun p -> p.GetProperty("@id").GetString())
                            |> List.filter (fun id -> not (id.StartsWith "#") && not (id.Contains "://"))

                        Expect.isNonEmpty parts "expected file references in hasPart"

                        for part in parts do
                            Expect.isNotNull (box (entryFor part)) $"hasPart '{part}' not in zip")

            testCase "run crate contains the assay and study files it references" <| fun () ->
                let result = packFixture (Fixtures.validArc ())

                withZip (item "MyRun" result) (fun zip ->
                    Expect.isNotNull
                        (box (zip.GetEntry "assays/MyAssay/dataset/data.csv"))
                        "expected the referenced assay data file in the zip")

            testCase "a CWL default reaches the run crate as the input value" <| fun () ->
                let result = packFixture (Fixtures.defaultedInput ())

                withZip (item "MyRun" result) (fun zip ->
                    use document = JsonDocument.Parse(entryText zip "ro-crate-metadata.json")

                    let hasDefault =
                        document.RootElement.GetProperty("@graph").EnumerateArray()
                        |> Seq.exists (fun e ->
                            let text (name: string) =
                                match e.TryGetProperty name with
                                | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                                | _ -> null

                            text "name" = "input_file" && text "value" = "hello")

                    Expect.isTrue hasDefault "expected a PropertyValue input_file with value hello")

            testCase "LFS pointer file is included as pointer text" <| fun () ->
                let result = packFixture (Fixtures.lfsPointerDataFile ())

                withZip (item "MyRun" result) (fun zip ->
                    Expect.equal
                        (entryText zip "assays/MyAssay/dataset/data.csv")
                        lfsPointerText
                        "expected the raw pointer text")

                match (item "MyRun" result).Status with
                | Uploadable(_, _, pointers) ->
                    Expect.equal pointers [ "assays/MyAssay/dataset/data.csv" ] "expected exactly the pointer file"
                | other -> failtestf "expected Uploadable, got %A" other

            testCase "LFS pointer files are listed in ordinal order, whatever the order of hasPart" <| fun () ->
                let result = packFixture (Fixtures.lfsPointersInFolderAndFile ())

                withZip (item "MyRun" result) (fun zip ->
                    let referenced = Pack.referencedFiles (entryText zip "ro-crate-metadata.json")

                    Expect.equal
                        (referenced |> List.filter (fun path -> path.EndsWith "/zdata" || path.EndsWith "/a.csv"))
                        [ "assays/MyAssay/zdata"; "assays/MyAssay/dataset/a.csv" ]
                        "the fixture needs the folder before the file in hasPart")

                match (item "MyRun" result).Status with
                | Uploadable(_, _, pointers) ->
                    Expect.equal
                        pointers
                        [ "assays/MyAssay/dataset/a.csv"; "assays/MyAssay/zdata/p.csv" ]
                        "expected both pointer files in ordinal order"
                | other -> failtestf "expected Uploadable, got %A" other

            testCase "a workflow file that is still an LFS pointer makes the item fail" <| fun () ->
                let fixture = Fixtures.validArc ()

                let pointerTool =
                    { fixture with
                        ExtraFiles =
                            fixture.ExtraFiles
                            |> List.map (fun (path, content) ->
                                if path = "workflows/MyWorkflow/tool.cwl" then path, lfsPointerText else path, content) }

                match (item "MyWorkflow" (packFixture pointerTool)).Status with
                | PackFailed message ->
                    Expect.stringContains message "workflows/MyWorkflow/tool.cwl" "the message names the file"
                | other -> failtestf "expected PackFailed, got %A" other

            // ARCtrl 3.3.0 stamps `dateCreated` and `datePublished` at every write unless a timestamp
            // is passed, and Pack passes none, so full byte-identity across packs is out of reach here.
            // Everything the assembly controls must be identical: entry set, ordering, timestamps,
            // compression and file contents. The metadata may differ only in those stamps.
            testCase "packing the same directory twice is identical except ARCtrl's date stamps" <| fun () ->
                use written = write (Fixtures.validArc ())
                let first = Pack.pack written.Directory
                let second = Pack.pack written.Directory

                let normalized (json: string) =
                    let replace (name: string) (text: string) =
                        Text.RegularExpressions.Regex.Replace(
                            text,
                            $"\"{name}\": \"[^\"]*\"",
                            $"\"{name}\": \"<normalized>\""
                        )

                    json |> replace "dateCreated" |> replace "datePublished"

                for identifier in [ "MyWorkflow"; "MyRun" ] do
                    withZip (item identifier first) (fun firstZip ->
                        withZip (item identifier second) (fun secondZip ->
                            let names (zip: ZipArchive) =
                                zip.Entries |> Seq.map (fun e -> e.FullName) |> Seq.toList

                            Expect.equal (names secondZip) (names firstZip) "expected identical entry sets"

                            for name in names firstZip do
                                if name = "ro-crate-metadata.json" then
                                    Expect.equal
                                        (normalized (entryText secondZip name))
                                        (normalized (entryText firstZip name))
                                        "expected identical crate metadata modulo date stamps"
                                else
                                    Expect.equal
                                        (entryText secondZip name)
                                        (entryText firstZip name)
                                        $"expected identical content for '{name}'"))

            testCase "referenced file missing from the working tree fails the pack" <| fun () ->
                use written = write (Fixtures.validArc ())
                File.Delete(Path.Combine(written.Directory, "assays", "MyAssay", "dataset", "data.csv"))
                let result = Pack.pack written.Directory
                expectUploadable (item "MyWorkflow" result)

                match (item "MyRun" result).Status with
                | PackFailed message ->
                    Expect.stringContains message "assays/MyAssay/dataset/data.csv" "expected the missing path"
                | other -> failtestf "expected PackFailed, got %A" other

            testCase "crate over the upload limit fails the pack" <| fun () ->
                use written = write (Fixtures.validArc ())
                let oversize = Array.zeroCreate<byte> (105 * 1024 * 1024)
                Random(42).NextBytes oversize
                File.WriteAllBytes(Path.Combine(written.Directory, "assays", "MyAssay", "dataset", "data.csv"), oversize)
                let result = Pack.pack written.Directory
                expectUploadable (item "MyWorkflow" result)

                match (item "MyRun" result).Status with
                | PackFailed _ -> ()
                | other -> failtestf "expected PackFailed, got %A" other
        ]
    ]
