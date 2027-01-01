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

Before activation, recovery, the first feed write and the final installer upload, the dispatcher checks the numbered journal entries and verifies each referenced proof against its recorded digest. It checks that history again before reporting a successful operation. Lost or changed evidence stops the operation and retains the claim for inspection.

## A staged service replacement

Choose the signed `staged` route for a reviewed service replacement that needs the installed gateway for live sign-in. Exercise both desktop versions against the isolated data and retain the [eight rehearsal bundles](protocol.md) before requesting approval. Keep the current feed and shared installer in place through activation and both enrolled client checks. A rehearsal cannot count as either check.

The supplied [staged adapter](../src/Dispatch/StagedSiteAdapter.cs) is internal to the one-order host. Generic dispatch callers cannot supply a staged adapter. It selects the fixed package files and constructs journal evidence from measured results. The private binding owns the real maintenance lock, durable backup files, database measurements, service control and enrolled client visits. Keep the measured files, command receipts and native evidence on protected storage with the job. Do not send business data in the handoff.

| Step | Evidence and effect |
| --- | --- |
| FreshBackup | Supply a `VerifiedImage` for the exact original service after verifying a restore of the backup. |
| RecheckBaseline | Read a consistent `WorkState` and compare it with the backup before changing the service. |
| Activate | Pause writes and pass the protected work state to the gate immediately before each effect in `ChangeAsync`. After migration, compare the earlier fields with the original, then durably record the `MigrationFence` before allowing any writes. A lost reply requires an independently settled activation and that same retained fence. |
| OldClient and NewClient | Return a fresh `NativeAcceptance` for each enrolled Windows executable. Verify authenticated access, permissions and reopening saved work through the activated service. Each observation binds the operation, instance, service manifest, exact executable, time and distinct receipt digest. Missing or simulated sign-in holds publication. |
| Workstation | After publication, reopen the installed candidate through its normal update channel. Verify a third distinct native observation and compare its decisions with a current service reading. |
| ProtectLaterWrites | Before recovery, quiesce writes and verify a current image against the candidate. Supply `ProtectedWrites` only after proving that the complete history extends the original backup, including any later work. |
| Recover | Use exactly `SiteSelection.Recovery.Target` under the same write fence. Compare current protected work again at the first effect and keep it protected through every subsequent gate. Keep both images. |
| VerifyRecovery and ReopenSavedWork | Supply `RecoveryReadback` from the selected image and running reader, followed by fresh `RecoveryClients` for both desktops. Verify the same instance, effective decisions and saved work before reopening access. |

Capture all three `WorkState` hashes from a single consistent snapshot. Include the source identity, ordered durable command history and exact assertion reservations in the write head. Cover saved business records and documents, and the independently interpreted active revisions, approvals, declines and queues. Only verified append-only audit entries and valid monotonic guard-clock advances may be set aside. Verify that the service and source identities match, earlier history is complete and the clock remains healthy before attesting `CompleteHistory`. Compare the migrated database in the prior schema projection as well as its new representation. A schema change can alter the saved record shape while preserving decisions and write history. Both enrolled desktops must reproduce the expected decisions on reopening.

If the protected state still matches the post-migration fence, use the original reader and its own verified backup. A verified return reports `Recovered`. When later writes exist, use the compatible candidate and the protected later image. A verified return reports `RecoveredForward`. For example, a declined revision must stay closed after recovery even if an earlier reader could open all the restored rows. Either recovery leaves workstation publication on hold. Verify the resulting service and starting state before any fresh decision. Incomplete history, unexplained drift or a failed readback keeps the operation under review.

## VM custody

Use the one-order [StagedOrderHost](../src/Dispatch/StagedOrderHost.cs) inside the separately supervised Windows process. Supply fixed local `DispatchPaths`, a `LocalOrder` with the independently reviewed operation ID and approval and distribution fingerprints, and an explicitly constructed `IStagedControls`. The host has no listener, command interpreter, service registration or automatic inbox processing. The read-only receiver and folder reader never dispatch an order.

The supervisor owns and awaits the task returned by `RunWindowsAsync(untilCustody, stopping)` through completion. Give it separate cancellation tokens for the requesting connection and VM shutdown. A request can await the host's `Custody` task to obtain the durable handoff. A null result means the host did not acknowledge custody. Inspect the final task and journal. Never restart a job in response to a timeout or a missing reply.

After verifying the local files, claiming the operation, obtaining the exclusive lease and checking the budget, the dispatcher writes and rechecks `custody.json` in the operation folder. Its identity, destination and deadline must match the reviewed order. Only a trusted host can acknowledge custody after verifying that receipt and its live supervision. A cached package, a preflight result or a pending receipt cannot establish safe disconnect.

Once custody is recorded the VM finishes under its own clock, local stop marker and recovery limits. Losing the requesting connection can no longer cancel that order. A VM shutdown request stops forward work and allows the approved recovery interval. Configure supervision to wait for the result. A stopped host or damaged claim still requires inspection. The dispatcher never restarts an interrupted order automatically.

### Private binding for the staged host

- Pin the installed destination, service instance, authenticated gateway and reviewed procedure independently. Acquire an exclusive lease covering the operation. Measure active service files and saved data directly. Read the actual stable envelope through the distribution route.
- Bind the backup, activation, settlement and recovery controls to the procedures above. Use the supplied service stream under the pinned procedure. A settled activation must come from the durable record for the same operation. Keep uncertain service states fenced even when disposing the operation lease.
- Bind each `NativeRequest` to a fresh enrolled visit through the pinned gateway. Capture its operation, one-use challenge, purpose and independently measured executable and service identity in the retained receipt. The prior and candidate probes may run sequentially on the same authorized machine. They must work independently of the requesting laptop after handoff. A missing native client or gateway prevents publication.
- Reopen each retained native trace and backup by its private location. Verify its actual bytes, operation and subject before reporting the result. The public journal verifies its numbered proof records. The private binding remains responsible for the underlying traces and images.
- Publish the supplied installer and signed envelope conditionally under the old feed digest. Under the publication lock, hold decision changes and pass the current service reading into the gate immediately before writing. If decisions drift after either client visit, leave the feed unchanged and protect later work. Return the complete installer download from the normal update path. The adapter checks its length, trailing data and digest. The separate shared installer transfer uses the existing fixed Windows delivery channel.
- Monitor availability continuously through the requested interval. Fail on interruptions and unexpected service or feed changes. The dispatcher independently checks elapsed time and the final service and feed.

The [host tests](../tests/StagedOrderHostTests.cs) simulate these controls and the installer channel with fictional data. They establish no Windows supervision, sign-in, network access or production readiness.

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
