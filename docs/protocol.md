# Release protocol v1

A version number is a label. A file identity is a SHA-256 digest of its bytes. A release decision also needs a specific destination, operator, window, starting state and evidence. All JSON records use UTF-8 and lower camel case fields. The reader rejects duplicate and unexpected fields in typed records. Digest strings are uppercase hexadecimal. Source revisions are full lowercase Git object IDs.

## Read-only local review

An operator can supply a private profile to `inspect`. The example below illustrates its shape. The two placeholders must come from independent, trusted records. Keep the profile outside the checkout. Relative paths resolve from the profile folder.

```json
{
  "candidate": "candidate.json",
  "baseline": "previous-stable.json",
  "artifacts": {
    "installer": "installer.bin",
    "executable": "extracted-desktop.bin",
    "backend": "service.zip"
  },
  "publisherSha256": "<trusted publisher certificate SHA-256>",
  "reviewedManifestSha256": "<independently reviewed service manifest SHA-256>"
}
```

Use retained local files only. Never open an unsolicited profile. This is a local operator input with filesystem paths, excluded from the machine-to-machine handoff. The checker verifies the exact [Companion signed envelope](https://github.com/Echo-Scorpion/pcmrp-companion/blob/main/scripts/release/companion/ReleaseManifest.ps1), version progression, installer size, desktop executable, ZIP and every listed member of the independently selected service manifest. It never extracts or executes the files. It uses a pinned certificate and SHA-256 CMS signature, checks validity dates and does not establish system certificate trust. Verify the actual Windows publisher, enrollment, authenticated service and private operational evidence separately.

## Handoff folder

The inbox has fixed leaf names. No scripts, execution arguments, caller-controlled paths or trust settings belong in an inbox. The receiving operator supplies a separate trusted policy. Publisher and operator have distinct certificates.

| File | Meaning |
| --- | --- |
| baseline.json | Verified previous signed stable envelope |
| candidate.json | Frozen signed candidate envelope |
| installer.bin, desktop.bin, service.zip | The three artifacts bound by the candidate |
| evidence.json | Evidence index binding the client pair, route, reviewed manifest, revisions and receipt fingerprints |
| receipts/&lt;check&gt;.bin | Connected preflight only. Original bytes of each supporting receipt referenced by the signed evidence index. |
| approval.p7m | Attached CMS approval over the exact approval JSON, written last |
| stable.json | Required for practice and for the signed distribution supplement. Its selected payloads must match the candidate. |

The authorization record contains the scope, operation ID, destination, recovery owner, SHA-256 of the baseline, candidate and evidence records, UTC approval and expiration times and minutes reserved for recovery and observation. The time window must be current and fit within 24 hours. The exact record types and required proof names are in [Approval.cs](../src/Protocol/Approval.cs).

The practice scope is `companion-practice-v1`. Fixtures use ephemeral test identities. Practice can change only the generated isolated folder. The distinct `companion-connected-v1` scope supports read-only preflight. An evidence index binds references and does not independently prove that Windows acceptance happened. Operational review still needs the actual supporting records, an authenticated operator, current target state and revocation checks. Neither file check establishes production authority.

## Receiver policy

For the VM updater's read-only `preflight POLICY INBOX` command, obtain the policy and starting record independently from the receiving operator. Keep both files outside the delivery. These examples show the shape only. Placeholder hashes intentionally fail.

```json
{
  "publisherSha256": "<pinned publisher certificate digest>",
  "operatorSha256": "<pinned operator certificate digest>",
  "destination": "example-stable-channel",
  "currentRecord": "retained/current.json",
  "reviewedManifestSha256": "<reviewed candidate service manifest digest>"
}
```

Resolve `currentRecord` relative to the policy file. The retained record must be signed for the stable channel and match the exact approved starting record. Supply one regular file, 1 byte through 16 MiB, under `receipts/<check>.bin` for each name in [Evidence.RequiredFor](../src/Protocol/Approval.cs). The signed evidence record's `upgradeRoute` selects the exact, case-sensitive set. Missing or extra names stop preflight. The reader compares file digests with the operator-signed selection. It never executes the contents or infers whether the underlying checks really passed.

### Two stages for service replacements

Select `staged` explicitly to rehearse on one Windows computer. The signed record keeps the v1 shape. This route requires distinct service manifests, distinct prior and candidate executables and scope `companion-connected-v1`. Repackaging the same service files cannot distinguish the installed versions during recovery. The route is unavailable for the practice coordinator. Earlier readers reject this route. Deploy matched tools through a separately authorized process before using it.

1. **Before approval**, review eight independent files with distinct digests. Supply `sourceChecks`, `publisher`, `desktopLifecycle`, `priorCompatibility`, `candidateCompatibility`, `recovery`, `affectedWorkflows` and `operatorReview`. Keep tested and merged revisions identical. Label what ran in isolation, what was simulated and what remains to verify during activation. A failed or incomplete rehearsal stays on hold.
2. **After authorized activation**, an independently installed site host must obtain fresh observations through the actual gateway for each exact enrolled desktop. Require sign-in, permissions and reopening saved work for both versions before any feed publication or installer change. An isolated result can never satisfy these live checks. If a check fails, keep distribution held and protect later writes before choosing recovery.

The original routes retain all 17 signed receipt names, including distinct `oldNativeSignIn` and `newNativeSignIn` receipts. Use `reviewed` for an independently reviewed service replacement under that procedure and `unchanged` for a pinned service. A preflight alone can accept the earlier `standard` service route. Connected distribution cannot.

Use an immutable receiver-owned folder for review. Windows preflight keeps read handles open while checking the delivery. A preflight succeeds only if the time reserved for recovery and observation is still available at completion. `PreflightOnly` is a point-in-time comparison. No service state, enrollment, live backup, operator availability, revocation, workstation acceptance or deployment authority is established by reading these files. A practice fixture cannot be promoted by copying it to a new folder.

## Compare a retained service

The optional `previousService` object in the private review profile contains `archive` (a path to the prior service ZIP) and `reviewedManifestSha256` (its independently reviewed manifest hash). Both records must verify under the selected publisher. The inspector validates the archives and every file without extraction. It reports retained, added, replaced and removed file counts and compares the build and runtime lock hashes. A missing or changed lock requires review. Matching locks alone do not establish a supported upgrade. Without this object, the comparison is unavailable.

## Signed distribution supplement

An approval alone permits file preflight only. A connected delivery adds three files to the v1 inbox. `stable.json` is the signed stable envelope for the same candidate payloads. `setup.bin` is the exact shared workstation installer, which can include more than the desktop installer. `distribution.p7m` is a second attached CMS signature by the pinned approval identity. It binds the following fields.

| Field | Meaning |
| --- | --- |
| `scope`, `operationId` | A signed distribution scope and the same operation ID as the connected approval |
| `approvalSha256`, `decisionSha256` | Hash of the attached approval bytes and the fingerprint reviewed by the operator |
| `stableSha256`, `setupSha256`, `setupBytes` | Exact final envelope and shared setup, limited to 2 GiB |
| `targetSha256`, `procedureSha256` | Two distinct hashes of the receiver's own destination configuration and reviewed procedure descriptor |
| `expectedMinutes`, `deadlineUtc` | Measured forward budget and absolute UTC finish deadline |

The ordinary scope `companion-distribution-v1` still expires within one hour of approval. Only a new, explicitly reviewed `staged` order may use `companion-distribution-staged-window-v1`. That scope requires the exact approved end time, more than one hour and at most 24 hours after approval. Both ends check the scope and the route bound to the approval. Older receivers reject the new scope. A longer approved window never extends an existing signature or changes the measured one-hour result.

The latest permitted start is **strictly before** the deadline minus the forward, recovery and observation budgets. Check this both before and after reading large files. The deadline cannot exceed the signed window. A receipt never resets either clock. The receiver also checks the operator's receipt index, every corresponding file and the final payload selection. Changed services need the reviewed route. Unchanged services stay pinned.

Keep the receiver policy, current record, destination and procedure outside the delivery. The operator records their trusted identities independently. A procedure fingerprint identifies reviewed installed behavior. The delivery cannot supply commands, trust settings or executable procedures. Keep all files and evidence on protected local storage. Verify the actual target, backup, live clients and recovery separately. A `DistributionPreflightOnly` result cannot establish any of those facts.

The operator tool and the VM updater each describe their host boundary in their own README.

## Prepare the large files before approval

Use a protected, nonserved staging folder outside the receiver inbox, application folders and publication paths. The optional cache has exactly seven regular files. It contains `baseline.json`, `candidate.json`, `stable.json`, `installer.bin`, `desktop.bin`, `service.zip` and `setup.bin`. No order, receipts or trust inputs belong there. The setup wrapper is matched by digest. Independently verify its signature, enrolled configuration and contents before selecting that digest.

On Windows the operator runs `prepare-cache PLAN NEW_FOLDER` in the release console. It checks file identity independently of open qualification work. It creates no decision. Restrict local and receiving paths to your private staging roots. Never point a web server, updater or installation task at this folder.

Before sending any order, use a protected transfer and have the receiver run `cache-check POLICY CACHE CANDIDATE_SHA STABLE_SHA SETUP_SHA` with hashes obtained from a separate trusted review. The first two hashes are for the signed envelopes. The third is for the entire setup wrapper. Never derive expected values from incoming files. The policy and retained baseline must be outside the cache. `PayloadsOnly` establishes no authority to sign, promote or disconnect.

Once the exact selection has passed all requirements and the operator has issued a current order, compare the seven files to the signed handoff again. On any difference, stop. Supply all original files for the signed route under `receipts/`, followed by `evidence.json`, `distribution.p7m` and finally `approval.p7m`. Assemble outside the watched folder. Run the complete `distribution` check on the assembled folder. The signed records remain authoritative even if the cache was previously verified. A reviewed site transport must provide atomic handoff and acknowledge custody. Neither command sends files or starts the host.

## Compatibility

Both projects ship a copy of the same protocol source for standalone builds. Before accepting a change, compare the protocol files and cross-test an exercise created by the release console with the VM command line. If the shape changes, introduce a new scope version. Keep old and new desktop checks separate. A signed stable record may differ by channel only in its payload and must preserve all selected artifact fingerprints and installer size.

## Keeping a cold backup intact

The staged host checks the running service first. Only the original recheck immediately after a verified backup may also accept a stopped service. Report `Healthy = false` and `QuiescedImageSha256` only after independently comparing the stopped installation, archived image and complete work to that backup. A stopped reading cannot claim a restore. Verify the stopped state again under the activation lock. An online reading leaves the optional property unset. Later checks, including publication, reject any stopped-original claim.

Keep the site lease until a refused transition is settled. Resume the unchanged original only with evidence that no activation started and the original is intact. Preserve the stopped state for review if the operation, physical image or saved work is uncertain.

## Current limits

Practice assumes the operator has exclusive control of a fresh local folder. The fixture marker and receipt journal are local files and have no independent authority. Never place these folders in a public checkout or a location writable by unrelated users. The worker never requests an administrator token. The operator console can sign a connected order on Windows. Activating a real service, running a database procedure, updating workstations and publishing still require a separately reviewed site integration.
