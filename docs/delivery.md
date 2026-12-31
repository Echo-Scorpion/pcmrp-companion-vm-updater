# VM delivery and recovery

**The Windows connection probe only reads the shared installer.** The receiver and probe have separate entry points. Neither executes an incoming order. The dispatch library can replace an installer through Graph when used by an independently reviewed site host. There is no production host in this repository.

## Verify an order locally

```powershell
dotnet run --project src/Updater -c Release --no-build -- distribution $policy $target $procedure $inbox
```

Use the [receiver policy](protocol.md#receiver-policy) and [distribution supplement](protocol.md#signed-distribution-supplement). The first three files come from the receiver. File preflight hashes the target and procedure as opaque bytes. It verifies the exact order, artifacts and budget and reports `DistributionPreflightOnly`. This leaves live site checks and execution pending.

## Check an existing shared setup on Windows

Use a dedicated application and [selected permissions](https://learn.microsoft.com/en-us/graph/permissions-selected-overview) scoped to the installer folder. Keep the JSON target private. Capture exact values from an independently verified starting state.

| Fields | Expected value |
| --- | --- |
| `tenantId`, `clientId` | Tenant and application GUIDs |
| `certificateSha256` | SHA-256 of the enrolled public certificate in uppercase hex |
| `siteHost` | Exact lowercase SharePoint tenant host without scheme or path |
| `driveId`, `folderId`, `itemId` | Drive, parent folder and existing Setup.exe item IDs |
| `expectedETag`, `previousSetupSha256`, `previousSetupBytes` | Quoted strong entity tag, uppercase digest and complete byte count |

For an authorized administrator check, run the following in a private console. It downloads the entire file without saving its contents. Confirm the original tag, parent, drive, name, length and digest. The connection checks both metadata reads and keeps the Graph bearer on its original host.

```powershell
dotnet run --project src/Delivery -c Release --no-build -- check-folder $target
```

The program checks the Windows machine certificate pin, validity and client authentication purpose. The non-exportable CNG RSA key must be signing-only and at least 3072 bits. Separately verify the dedicated virtual account for the Windows service named `PCMRPCompanionDelivery`. Give it read access to its own key, signed package and private configuration. Under its service name in common application data, provide `target.json`, `connection.json` containing only `targetSha256`, and a writable `status` folder. The digest covers exact target bytes. Site administrators own enrollment, ACLs and registration.

A start or custom control 128 requests one read. Check `status/latest.json` for a new attempt, corresponding PID, start time and target pin. `Checking` is progress. `VerifiedReadOnly` confirms an exact read. Investigate `Held` and stale results. Budget for the complete transfer within the probe's 15-minute timeout. An administrator's successful check cannot establish service-account access.

## Site integration

The separate `Companion.Dispatch` library takes a trusted installed implementation of `IReleaseSite` and administrator-controlled local paths. It has no listener or command line. No code supplied in a delivery runs. Each adapter must measure real effects, return independent evidence, honor cancellation and leave no background effect in flight after returning.

1. Protect the inbox and use a dedicated persistent journal outside it per destination. Acquire an exclusive maintenance lease that leaves normal service intact. Verify ownership, enrollment, space, revocations, active service, feed and old shared setup. Verify a fresh backup. Check the baseline again under the lease.
2. Apply a reviewed change only when the service changed. Verify health and both native client versions. Check the old shared installer tag again. Call the supplied stop and time check immediately before every observable change. Keep the original deadline.
3. Conditionally publish the signed feed and verify its bytes and the downloaded installer. The library requests a [deferred upload session](https://learn.microsoft.com/en-us/graph/api/driveitem-createuploadsession?view=graph-rest-1.0) for the retained item with its original tag. It sends sequential 10 MiB fragments, rechecks the old tag, requests explicit completion and verifies fresh metadata and the full download. Require exclusive writer access. Verify deferred responses, permissions and concurrency behavior separately before enabling a host. The tests use fictional HTTP responses.
4. Verify a workstation and monitor for the full observation period. Include transfer time, service work, rollback and observation in the approved budget. Keep all operational receipts private.

The receiver rejects unlisted files in the release folder and in `receipts`. The distribution check holds read handles for the complete selection, retained baseline and receipts until it finishes. Protect both folders from other writers throughout the run.

A journal `stop` marker blocks forward work at the next gate. Before publication the adapter must settle uncertain activation, preserve later writes and retain enough time to restore, verify and reopen saved work. A failure to prove those steps leaves `NeedsReview`. Once a feed might have changed, the result is `Partial` on failure. The host records possible visibility before the final upload fragment. It can perform a bounded readback but cannot automatically retry.

The first successful adapter check immediately before the feed write marks possible visibility. A stop at that check permits recovery before publication. A recorded intent alone still requires inspection after a crash. Check the entire recovery reserve immediately before the first restore write. Subsequent restore actions consume that reserve and must finish before the absolute deadline.

## Inspect an interruption

Preserve the journal. With the host stopped, inspect the last known action even if the inbox is unavailable or the order expired.

```powershell
dotnet run --project src/Updater -c Release --no-build -- incident $journal
```

| Result | Operator response |
| --- | --- |
| HeldForInspection | Recheck the starting state before any fresh decision. |
| ServiceUncertain | Verify service ownership, active version, data and later writes. |
| PublicationUncertain | Read the feed, downloadable installer, shared setup and workstation state. Some clients may already have updated. |
| Missing or damaged history | Treat all effects as unknown. Preserve evidence for the recovery owner. |

A short exclusive lock on `claim.guard` serializes the replay check and the initial claim. Each operation stores a separate `progress.json` with the expected event count, a digest chain starting at the claim, and the digest of the final result when available. A missing checkpoint, lost tail, orphan proof, interrupted checkpoint write or inconsistent result makes the history unusable. Retain these files together in a protected journal.

The report summarizes recorded intent only. It cannot establish current state, unlock a claim, retry, deploy or authorize a disconnect. Keep interrupted and partial claims until the recovery owner reconciles every effect.
