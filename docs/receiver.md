# Read-only Windows receiver

`Companion.VmReceiver.exe` compares a locally retained stable record with an independent anchor. When an incoming folder contains a delivery, the receiver also runs [preflight](protocol.md#receiver-policy). It never executes the delivery. Installing or restarting the receiver leaves the application service and workstation distribution alone.

## Exercise the host

Build the solution in Release mode as described in the [README](../README.md). From PowerShell 7 on Windows run

```powershell
./scripts/Test-Receiver.ps1
```

This uses temporary test identities. It verifies fresh receipts, rejection of a changed baseline, recovery and rejection of an incomplete handoff. It needs no administrator rights, service registration, network share or production material.

## Prepare an instance

The executable has two mutually exclusive entry points. `--check ABSOLUTE_FOLDER` checks one local instance, writes its receipt and exits. Use it only on a private test folder that has no concurrent writer. `--service` accepts no extra arguments and uses the Service Control Manager with the fixed name `PCMRPCompanionVmUpdater`. The service reads its instance under the common application data directory, in `PCMRPCompanionVmUpdater`.

| Relative path | Provisioned by | Receiver access |
| --- | --- | --- |
| `anchor.json` | Administrator, independently of each incoming delivery | Read |
| `baseline.json` | Administrator, previously verified stable record | Read |
| `policy.json` | Operator, required for a nonempty inbox | Read |
| `inbox/` | Authorized transfer, initially empty | Read |
| `status/` | Administrator, initially empty | Create and replace local receipts |

Use an ordinary local directory for each entry. Keep executable files and the instance root under administrator control. Give a dedicated low-privilege service identity read and execute access to its binaries and write access only to its status folder. Keep the service identity separate from the operator who stages files. Do not grant access to application databases, signing keys, service control for the application, or the workstation feed.

The administrator supplies the anchor as UTF-8 JSON. Both values below are placeholders. Supply uppercase SHA-256 digests for the approved publisher certificate and the exact retained signed record bytes.

```json
{
  "publisherSha256": "<publisher certificate SHA-256>",
  "baselineSha256": "<signed baseline file SHA-256>"
}
```

For a handoff, use the same publisher in the [receiver policy](protocol.md#receiver-policy), set `currentRecord` to `baseline.json`, and use the independently approved operator identity and destination. A missing policy is acceptable only while the inbox is empty. The retained baseline changes only through a separate operator procedure after verifying actual deployment. Keep the old record and recovery evidence.

## Read a fresh result

The service checks at startup and when it receives control 128. There is no timer, remote listener or deployment queue. A refresh while the service is busy can be coalesced. For an installed instance an authorized operator can request a check using

```powershell
sc.exe control PCMRPCompanionVmUpdater 128
```

Record the previous `attempt` first. Wait for `status/latest.json` to contain a different attempt, the running service process ID and a final observation with a fresh `observedUtc`. If a check was already in progress, request a new one after it finishes. Read and close the file promptly. Each receipt is replaced as a unit. Treat a missing, stale or unreadable receipt, an unresponsive service or an unexpected process as a hold. A status write failure terminates the service.

| Observation | Meaning |
| --- | --- |
| `Checking` | The check is in progress. |
| `AwaitingHandoff` | The retained record verifies and the inbox is empty. This says nothing about the running application. |
| `Held` | An input was missing, inconsistent or rejected. Keep the previous application and feed in place. |
| `PreflightOnly` | The package passed static intake. The operator must still check the live starting state, work continuity, authorization and recovery. |

All observations leave `deploymentAuthorized`, `liveStateVerified` and `safeToDisconnect` false. Foreground exit codes are 0 for a completed check, 1 for a processing failure, 2 for invalid arguments and 3 for a recorded hold.

For removal, stop just the receiver, preserve the receipts and operator files, and remove only the verified receiver registration and package. Site-specific installation, access rules and rollback scripts belong in the operator's private records.
