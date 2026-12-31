# PCMRP Companion VM Updater

[![Build and verify](https://github.com/Echo-Scorpion/pcmrp-companion-vm-updater/actions/workflows/checks.yml/badge.svg)](https://github.com/Echo-Scorpion/pcmrp-companion-vm-updater/actions/workflows/checks.yml)

A .NET 10 release coordinator for the [Companion Releases desktop tool](https://github.com/Echo-Scorpion/pcmrp-companion-releases). It verifies the files selected for a release, records intent before each change and distinguishes a clean hold from a partially delivered update.

**Development preview.** The only writable target is an isolated local exercise. The read-only inspector understands existing signed PCMRP Companion releases. There is no installed production service, remote listener, script runner or publishing credential in this project.

## Try an isolated upgrade

Use PowerShell 7, Git and the .NET 10 SDK. No administrator privileges or existing installation are needed.

```powershell
dotnet restore Companion.slnx --locked-mode
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
$exercise = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet run --project src/Updater -c Release --no-build -- new-demo $exercise
dotnet run --project src/Updater -c Release --no-build -- run $exercise
dotnet run --project src/Updater -c Release --no-build -- status $exercise
```

Expect a `Verified` practice receipt, with production authorization and safe disconnect both false. Repeating `run` returns the existing receipt. Use a new folder per exercise. Add `unchanged` to `new-demo` for a desktop-only fix. The generator creates ephemeral test identities and inert file contents. The workflow deliberately keeps the exercise on disk for inspection.

## Try a failure

```powershell
$failure = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
dotnet run --project src/Updater -c Release --no-build -- new-demo $failure
dotnet run --project src/Updater -c Release --no-build -- run $failure Login
Get-Content (Join-Path $failure 'target/work.txt')
```

The release is held with exit code 3. The previous service is restored and the fourth revision written after backup is still present. The exercise is file-based. It does not log in to Windows, install a desktop or restore a real database.

| Fault argument | Expected receipt for a changed service |
| --- | --- |
| Backup | Held before the service change |
| Service or Login | Recovered with the prior feed |
| Setup or Workstation | Partial because publication has already occurred |

`status` reads the saved receipt. After interruption, use `reconcile` on the same folder to inspect the recorded effect and continue only from a recognized state. An existing receipt blocks a second ordinary run. A file named `revoked` in the practice root stops further forward work when the next gate is reached. Preserve the journal, backup and current data if a receipt says `NeedsReview` or `Partial`. Never assume a published installer has been withdrawn.

## Inspect retained files

```powershell
dotnet run --project src/Updater -- inspect $privateProfile
dotnet run --project src/Updater -- preflight $trustedPolicy $incomingFolder
```

See the [protocol and profile example](docs/protocol.md). The [receiver policy](docs/protocol.md#receiver-policy) and retained stable record stay outside the delivery. Preflight checks that record, both signatures, the three candidate files, all 17 supporting receipts and the time reserved for recovery and observation. A successful command returns `PreflightOnly`. The operator must still verify the substance of each observation and the live starting state. No preflight outcome advances a job. Exit codes are 0 for a successful command, 1 for rejected input or processing error, 2 for usage and 3 for a run that did not verify.

## Windows host

On Windows, `dotnet run --project src/Windows -- --console $exercise` runs the same coordinator in foreground mode. The source includes an on-demand Windows service entry point for one controlled practice job. The repository never registers or schedules it. The console test does not qualify the Windows Service Control Manager lifecycle.

## Contribution and license

Read [AGENTS.md](AGENTS.md). Use fictional data and report skipped platform checks. The project is available under [Apache-2.0](LICENSE). See [NOTICE](NOTICE).
