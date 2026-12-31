# Run only the foreground receiver against a fresh fictional instance.
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows) { throw 'Run the Windows receiver test on Windows.' }

$repo = Split-Path -Parent $PSScriptRoot
$generate = Join-Path $repo 'src/Updater/bin/Release/net10.0/Companion.VmUpdater.exe'
$receiver = Join-Path $repo 'src/ReceiverService/bin/Release/net10.0-windows/Companion.VmReceiver.exe'
$test = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$fixture = Join-Path $test 'fixture'
$instance = Join-Path $test 'instance'
$null = New-Item -ItemType Directory -Path $test
$null = New-Item -ItemType Directory -Path "$instance/inbox", "$instance/status"
& $generate new-demo $fixture | Out-Null
if ($LASTEXITCODE) { throw 'Could not create the fixture.' }
$trust = Get-Content "$fixture/trust.json" -Raw | ConvertFrom-Json
Copy-Item -LiteralPath "$fixture/inbox/baseline.json" -Destination "$instance/baseline.json"
$initial = (Get-FileHash "$instance/baseline.json").Hash
$anchor = @{publisherSha256 = $trust.publisherSha256; baselineSha256 = $initial}
[IO.File]::WriteAllText("$instance/anchor.json", ($anchor | ConvertTo-Json -Compress))

function Confirm-ReceiverObservation([string]$Expected, [int]$Code) {
    $response = & $receiver --check $instance
    if ($LASTEXITCODE -ne $Code) { throw "Unexpected receiver exit code $LASTEXITCODE." }
    if ([IO.File]::ReadAllText("$instance/status/latest.json") -cne $response) {
        throw 'The receipt must match this invocation.'
    }
    $receipt = $response | ConvertFrom-Json
    $observation = $receipt.observation
    if ($observation.status -cne $Expected -or
        $observation.deploymentAuthorized -ne $false -or
        $observation.liveStateVerified -ne $false -or
        $observation.safeToDisconnect -ne $false) { throw 'Invalid authority or observation.' }
    if ($Expected -ceq 'AwaitingHandoff' -and $observation.stableRecordSha256 -cne $initial) {
        throw 'Unexpected baseline.'
    }
    if ([guid]$receipt.attempt -eq [guid]::Empty) { throw 'Missing attempt.' }
    return $receipt.attempt
}

$first = Confirm-ReceiverObservation 'AwaitingHandoff' 0
$again = Confirm-ReceiverObservation 'AwaitingHandoff' 0
if ($first -ceq $again) { throw 'The previous check was replayed.' }
[IO.File]::AppendAllText("$instance/baseline.json", ' ')
$null = Confirm-ReceiverObservation 'Held' 3
Copy-Item -LiteralPath "$fixture/inbox/baseline.json" -Destination "$instance/baseline.json"
$null = Confirm-ReceiverObservation 'AwaitingHandoff' 0
Copy-Item -LiteralPath "$fixture/inbox/approval.p7m" -Destination "$instance/inbox/approval.p7m"
$null = Confirm-ReceiverObservation 'Held' 3
if ((Get-FileHash "$instance/baseline.json").Hash -cne $initial) { throw 'Starting record changed.' }
Write-Host 'Verified fresh checks, changed baseline, recovery and incomplete delivery.'
exit 0
