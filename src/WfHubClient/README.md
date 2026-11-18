# WfHubClient

WfHubClient turns the workflows and runs of an ARC into Workflow RO-Crate zips ready for
deposition on [WorkflowHub](https://workflowhub.eu), and uploads them there on behalf of an
authenticated user. Packing works fully offline. `DataHubGit` (in `src/DataHubGit`) fetches an ARC
from a DataHUB into a temporary folder, ready for packing. The library started as the standalone
`arc-to-workflowhub` repository and now lives here beside the service that consumes it.

Every workflow in `workflows/` and every run in `runs/` is judged separately: first against the
same metadata requirements the `workflowhub` ARC validation package checks, then (only for
items that pass) by actually writing the RO-Crate and assembling the zip. Each item ends up
`Uploadable` (crate zip bytes included), `NotReady` (with every failed requirement's
explanation), or `PackFailed` (checks passed, but the crate could not be written, a referenced
file is missing, or the zip exceeds the upload limit of 99,000,000 bytes (`WorkflowHubLimits.MaxUploadBytes`)).

## Is my ARC depositable?

Build once (`dotnet build -c Release`), save this as `check.fsx` in the repository root (the
`#r` path resolves relative to the script), and run `dotnet fsi check.fsx`:

```fsharp
#r "nuget: ARCtrl, 3.3.1"
#r "src/WfHubClient/bin/Release/net8.0/WfHubClient.dll"
open WfHubClient

let result = Pack.pack @"C:\path\to\my\arc"
result.ArcLoadError |> Option.iter (printfn "ARC could not be loaded: %s")

if result.License.IsNone then
    printfn "The ARC has no LICENSE file; WorkflowHub requires the crate to specify a license."

for item in result.Items do
    match item.Status with
    | Uploadable(_, size, _) -> printfn "%s: ready (%d bytes)" item.Identifier size
    | NotReady failures -> printfn "%s: not ready\n  - %s" item.Identifier (String.concat "\n  - " failures)
    | PackFailed error -> printfn "%s: packing failed: %s" item.Identifier error
```

## Checking out an ARC

`DataHubGit` (in `src/DataHubGit`, see its README) checks an ARC out of a DataHUB with git, and
`Pack.WorkflowHubLfsInclude` (`workflows/**`) is the include list to pass it for WorkflowHub crates.
`Pack` reports an item as `PackFailed` when it would ship a file under `workflows/` or a `.cwl`
file that is still a pointer. For an `Uploadable` item, the third field lists the crate entries
that are still pointers (data files outside `workflows/`), so a caller can show the user which
files ship as pointer text.

```fsharp
#r "nuget: ARCtrl, 3.3.1"
#r "src/DataHubGit/bin/Release/net8.0/DataHubGit.dll"
#r "src/WfHubClient/bin/Release/net8.0/WfHubClient.dll"
open System
open System.Threading
open DataHubGit
open WfHubClient

use checkout =
    Checkout
        .checkout(
            "gitdev.nfdi4plants.org",
            1234,
            "<personal access token>",
            null,
            Pack.WorkflowHubLfsInclude,
            TimeSpan.FromMinutes 5.,
            CancellationToken.None
        )
        .GetAwaiter()
        .GetResult()

let result = Pack.pack checkout.Directory

for item in result.Items do
    match item.Status with
    | Uploadable(_, size, _) -> printfn "%s: ready (%d bytes)" item.Identifier size
    | NotReady failures -> printfn "%s: not ready (%d problems)" item.Identifier failures.Length
    | PackFailed error -> printfn "%s: packing failed: %s" item.Identifier error
```

## Licenses

WorkflowHub only accepts a license it can identify by its SPDX URL, so `pack` recognizes the
common license texts (MIT, Apache-2.0, BSD, the GNU family, MPL-2.0, Creative Commons,
Unlicense) from the ARC's `LICENSE` file and identifies the crate's license accordingly;
`PackResult.LicenseSpdxId` reports the identifier it settled on. An unrecognized license is
left unidentified rather than guessed. The upload then carries no license, and its owner can
set one on WorkflowHub afterwards.

## Uploading

`Client` talks to a WorkflowHub instance with the user's OAuth access token, which the caller
supplies and the client sends as `Authorization: Bearer`:
`getCurrentPerson` / `listTeams` for the team picker, `uploadCrate` (multipart POST, then a
policy PATCH that applies the chosen visibility; note the entry is briefly world-readable
between the two calls), `setVisibility` as the recovery call when that PATCH failed,
`getDescription` / `setDescription` to read and replace an entry's description, and
`createVersion` for adding a version to an existing entry (it reads the entry first and sends the
entry's own teams with the crate, because WorkflowHub answers the crate alone with HTTP 500). The
base URL is always an explicit parameter. Pass `https://dev.workflowhub.eu` to rehearse against
the sandbox; nothing defaults to production. The client never deletes or overwrites, and tokens
are never stored or logged.

### Getting an access token

WorkflowHub (SEEK) runs Doorkeeper with the authorization code grant and the scopes `read` and
`write`. Uploading needs both. The service registers a public client, so no client secret exists
and PKCE S256 proves possession of the code.

1. Send the user to `WorkflowHubApi.authorizeUrl(baseUrl, clientId, redirectUri, state, codeChallenge)`.
   The user logs in and confirms. A public client sees the confirmation page every time.
2. WorkflowHub redirects to `redirectUri` with `code` and `state`. The caller checks `state`.
3. `Client.exchangeAuthorizationCode(baseUrl, clientId, code, redirectUri, codeVerifier)` returns the
   access token. A refusal is a `Rejected` error whose detail holds only the OAuth `error` and
   `error_description` fields. An answer without `access_token` is a `Transport` error.
4. Use the token for `listTeams` and `uploadCrate`, then call
   `Client.revokeToken(baseUrl, clientId, token)` (RFC 7009) to end it.

WorkflowHub's token endpoint answers 500 unless the request sends `Accept: application/json`, so both
OAuth calls send it. The crate POST sends no `Accept` header, because SEEK then rejects the
multipart body.

## Layout

A single F# project, layered by compile order. The first six files are pure and depend on
ARCtrl only:

| Files | Contents |
|---|---|
| `Domain.fs`, `Api.fs`, `Protocol.fs`, `Licenses.fs`, `Requirements.fs`, `Readiness.fs` | Readiness requirements, JSONAPI parsing and shaping, WorkflowHub API constants. No I/O |
| `Pack.fs` | the `pack` pipeline (crate write plus zip assembly, with the LFS pointer guard) |
| `Client.fs` | the WorkflowHub HTTP client |

Tests live in `tests/WfHubClient.Tests` and run offline with the rest of the solution. The
checkout tests are in `tests/DataHubGit.Tests`. The live WorkflowHub round trip is skipped unless
you set `WFHUB_BASE_URL`, `WFHUB_TOKEN` and `WFHUB_TEAM_ID` by hand. The live DataHUB checkout is
skipped unless you set `DATAHUB_HOST`, `DATAHUB_PROJECT_ID` and `DATAHUB_PAT`. See the tests README.
