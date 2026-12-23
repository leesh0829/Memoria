[CmdletBinding()]
param([string]$Directory, [ValidateSet('main','writer','reader','lock','lease','lease-short')][string]$Worker = 'main')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../Updates/StateProtocol.ps1')
$names = @('app.state','launch.state','helper.state')
try {
if ($Worker -eq 'writer') {
    foreach ($index in 1..200) { foreach ($name in $names) { Publish-ProtocolState $Directory $name ("$index" + ':' + ('x' * 8192)) } }
    foreach ($name in $names) { Publish-ProtocolState $Directory $name ('200:' + ('x' * 8192)) }
    exit 0
}
if ($Worker -eq 'reader') {
    Publish-ProtocolState $Directory ("reader.$PID.ready") 'ready'
    $seen = @{}
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        $allFinal = $true
        foreach ($name in $names) {
            $readStarted = [DateTime]::UtcNow
            try { $value = Read-ProtocolState $Directory $name } catch {
                throw "Read failed: name=$name lease=$(Join-Path $Directory ($name + '.lock')) elapsedMs=$(([DateTime]::UtcNow - $readStarted).TotalMilliseconds); $($_.Exception.ToString())"
            }
            if (-not $value -and $seen.ContainsKey($name)) {
                $type = if ($null -eq $value) { '<null>' } else { $value.GetType().FullName }
                [Console]::Error.WriteLine((@{ Event = 'falsey-after-seen'; Name = $name; PID = $PID; Utc = [DateTime]::UtcNow.ToString('o'); IsNull = ($null -eq $value); RuntimeType = $type; OutputCount = @($value).Count; LastValid = $seen[$name] } | ConvertTo-Json -Compress -Depth 4))
                throw "Published state disappeared: $name"
            }
            if ($value) { $seen[$name] = @{ Prefix = $value.Substring(0, [Math]::Min(16, $value.Length)); ReadUtc = $readStarted.ToString('o') } }
            if ($value -and $value -notmatch '^([0-9]+):x{8192}$') { throw "Partial publication: $name length=$($value.Length) prefix=$($value.Substring(0, [Math]::Min(80, $value.Length)))" }
            if (-not $value.StartsWith('200:')) { $allFinal = $false }
        }
        if ($allFinal) { exit 0 }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Final commit/launch/completion message was lost'
}
if ($Worker -in @('lease', 'lease-short')) {
    $held = [IO.FileStream]::new((Join-Path $Directory 'classification.state.lock'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        Publish-ProtocolState $Directory 'lease.ready' 'ready'
        $limit = [DateTime]::UtcNow.AddSeconds(15)
        $signal = if ($Worker -eq 'lease-short') { 'lease.begin' } else { 'lease.release' }
        while (-not [IO.File]::Exists((Join-Path $Directory $signal))) {
            if ([DateTime]::UtcNow -ge $limit) { throw 'Lease fixture release deadline expired' }
            Start-Sleep -Milliseconds 10
        }
        if ($Worker -eq 'lease-short') { Start-Sleep -Milliseconds 400 }
    } finally { $held.Dispose() }
    exit 0
}
if ($Worker -eq 'lock') {
    # Deliberately deny rename; a publisher must recover after this transient lock.
    $lock = [IO.FileStream]::new((Join-Path $Directory 'locked.state'), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { Publish-ProtocolState $Directory 'lock.ready' 'ready'; Start-Sleep -Milliseconds 400 } finally { $lock.Dispose() }
    exit 0
}
} catch {
    # Child errors must survive the parent's disposable fixture cleanup.
    [Console]::Error.WriteLine(($_ | Format-List * -Force | Out-String))
    [Console]::Error.WriteLine($_.Exception.ToString())
    exit 1
}
$Directory = Join-Path ([IO.Path]::GetTempPath()) ('state-protocol-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $Directory | Out-Null
$diagnostics = Join-Path (Join-Path $PSScriptRoot '../.update-test-diagnostics') ('state-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $diagnostics -Force | Out-Null
$workers = [Collections.Generic.List[object]]::new()
$events = Join-Path $diagnostics 'workers.jsonl'
function Write-WorkerEvent($entry) {
    $entry | ConvertTo-Json -Compress -Depth 5 | Add-Content -LiteralPath $events -Encoding UTF8
}
function Start-Worker([string]$role) {
    $arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$PSCommandPath,'-Directory',$Directory,'-Worker',$role)
    $quoted = @($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    # Exercise this host's binder/runtime in every worker, including pwsh CI.
    $engine = if ($PSVersionTable.PSEdition -eq 'Desktop') { Join-Path $PSHOME 'powershell.exe' } else { Join-Path $PSHOME 'pwsh.exe' }
    $tag = $role + '-' + $workers.Count
    $stdout = Join-Path $diagnostics ($tag + '.stdout.txt')
    $stderr = Join-Path $diagnostics ($tag + '.stderr.txt')
    $process = Start-Process $engine -ArgumentList $quoted -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    # Retain the native handle before a fast asynchronous worker can exit.
    $handle = $process.Handle
    $workers.Add([pscustomobject]@{ Process = $process; Role = $role; Engine = $engine; Handle = $handle; Stdout = $stdout; Stderr = $stderr })
    Write-WorkerEvent @{ Event = 'start'; Utc = [DateTime]::UtcNow.ToString('o'); Role = $role; PID = $process.Id; Engine = $engine; Handle = $handle.ToInt64(); Stdout = $stdout; Stderr = $stderr }
    return $process
}
function Wait-Worker($process, [int]$timeout, [string]$failure) {
    $workerInfo = @($workers | Where-Object { $_.Process -eq $process })[0]
    $waited = $process.WaitForExit($timeout)
    $code = $null
    if ($waited) { $process.WaitForExit(); $code = $process.ExitCode }
    Write-WorkerEvent @{ Event = 'wait'; Utc = [DateTime]::UtcNow.ToString('o'); Role = $workerInfo.Role; PID = $process.Id; Engine = $workerInfo.Engine; TimeoutMs = $timeout; WaitForExit = $waited; ExitCode = $code }
    Write-Host "Worker role=$($workerInfo.Role) PID=$($process.Id) engine=$($workerInfo.Engine) WaitForExit=$waited ExitCode=$(if ($null -eq $code) { 'null' } else { $code })"
    if (-not $waited -or $null -eq $code -or $code -ne 0) {
        # Fixture errors only: expose a bounded copy even if artifact export fails.
        if (Test-Path -LiteralPath $workerInfo.Stderr) {
            $workerError = [IO.File]::ReadAllText($workerInfo.Stderr)
            Write-Host ("Failing worker stderr (first 16384 characters): " + $workerError.Substring(0, [Math]::Min(16384, $workerError.Length)))
        }
        throw "$failure; diagnostics=$diagnostics"
    }
}
try {
    # Regression: creation uses Move, but every subsequent publication must use Replace.
    # Run this script under both Windows PowerShell 5.1 and pwsh, without mocking IO.
    if ([IO.File]::Exists((Join-Path $Directory 'compatibility.state'))) { throw 'Replacement fixture already exists' }
    foreach ($index in 1..4) {
        $expected = "$index" + ':' + ([string][char]0x03A9) + ([string][char]0xD55C) + ('x' * 8192)
        Publish-ProtocolState $Directory 'compatibility.state' $expected
        if ((Read-ProtocolState $Directory 'compatibility.state') -cne $expected) { throw "Replacement lost UTF-8 frame $index" }
        if (@(Get-ChildItem $Directory -Filter '.message-*').Count -ne 0) { throw "Replacement leaked temporary/backup file $index" }
    }
    Write-Host "PASS native: initial and repeated atomic UTF-8 replacement on PowerShell $($PSVersionTable.PSVersion)"
    # Warm this exact production read callsite with both true not-found cases,
    # then prove a held existing-state lease produces a bounded sharing exception.
    function Read-ClassificationState([string]$parent) { Read-ProtocolState $parent 'classification.state' }
    if ((Read-ClassificationState $Directory) -ne '') { throw 'Missing state must remain empty' }
    if ((Read-ClassificationState (Join-Path $Directory 'absent-parent')) -ne '') { throw 'Missing directory must remain empty' }
    $classificationFrame = '1:' + ('x' * 8192)
    Publish-ProtocolState $Directory 'classification.state' $classificationFrame
    $leaseWorker = Start-Worker 'lease'
    $limit = [DateTime]::UtcNow.AddSeconds(10)
    while ((Read-ProtocolState $Directory 'lease.ready') -ne 'ready') {
        if ([DateTime]::UtcNow -ge $limit) { throw 'Exclusive lease holder did not initialize' }; Start-Sleep -Milliseconds 10
    }
    $sharingFailure = $null
    $started = [DateTime]::UtcNow
    try { $unexpected = Read-ClassificationState $Directory } catch { $sharingFailure = $_ }
    $elapsed = ([DateTime]::UtcNow - $started).TotalMilliseconds
    $stillHeld = -not $leaseWorker.HasExited
    [IO.File]::WriteAllText((Join-Path $Directory 'lease.release'), 'release')
    Wait-Worker $leaseWorker 10000 'Exclusive lease holder failed'
    if ($null -eq $sharingFailure) { throw 'Lease sharing violation was returned as missing/success' }
    $actual = $sharingFailure.Exception
    while (($actual -is [Management.Automation.RuntimeException] -or $actual -is [Reflection.TargetInvocationException]) -and $actual.InnerException) { $actual = $actual.InnerException }
    Write-Host "Native classification: type=$($actual.GetType().FullName) HResult=$($actual.HResult) elapsedMs=$elapsed holderStillActive=$stillHeld"
    if (-not $stillHeld -or $actual -isnot [IO.IOException] -or ($actual.HResult -band 65535) -ne 32 -or $elapsed -lt 1800 -or $elapsed -gt 10000) { throw 'Lease contention did not preserve bounded actual sharing failure' }
    if ((Read-ClassificationState $Directory) -cne $classificationFrame) { throw 'Read failed to recover exact frame after lease release' }
    foreach ($marker in @('lease.ready','lease.release','lease.begin')) { Remove-Item -LiteralPath (Join-Path $Directory $marker) -Force -ErrorAction SilentlyContinue }
    $shortLeaseWorker = Start-Worker 'lease-short'
    $limit = [DateTime]::UtcNow.AddSeconds(10)
    while ((Read-ProtocolState $Directory 'lease.ready') -ne 'ready') {
        if ([DateTime]::UtcNow -ge $limit) { throw 'Transient lease holder did not initialize' }; Start-Sleep -Milliseconds 10
    }
    [IO.File]::WriteAllText((Join-Path $Directory 'lease.begin'), 'begin')
    if ((Read-ClassificationState $Directory) -cne $classificationFrame) { throw 'Transient lease sharing retry did not recover exact frame' }
    Wait-Worker $shortLeaseWorker 10000 'Transient lease holder failed'
    Write-Host 'PASS native: production read distinguishes real missing paths from bounded sharing failure and recovers after persistent/transient lease release'
    Publish-ProtocolState $Directory 'locked.state' 'old'
    $locker = Start-Worker 'lock'
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ((Read-ProtocolState $Directory 'lock.ready') -ne 'ready') {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Lock fixture did not start' }; Start-Sleep -Milliseconds 10
    }
    Publish-ProtocolState $Directory 'locked.state' 'new'
    if ((Read-ProtocolState $Directory 'locked.state') -ne 'new') { throw 'Transient rename retry failed' }
    Wait-Worker $locker 10000 'Lock fixture failed'
    $readers = @(Start-Worker 'reader'; Start-Worker 'reader'; Start-Worker 'reader')
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (@(Get-ChildItem $Directory -Filter 'reader.*.ready').Count -ne 3) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Concurrent readers did not initialize' }; Start-Sleep -Milliseconds 10
    }
    $writer = Start-Worker 'writer' 
    Wait-Worker $writer 60000 'Concurrent publisher failed'
    foreach ($reader in $readers) { Wait-Worker $reader 60000 'Concurrent reader failed' }
    foreach ($name in $names) { if ((Read-ProtocolState $Directory $name) -ne ('200:' + ('x' * 8192))) { throw 'Final publication missing after process exit' } }
    if (@(Get-ChildItem $Directory -Filter '.message-*').Count -ne 0) { throw 'Temporary messages leaked' }
    Write-Host 'PASS native: atomic concurrent publication/polling, transient sharing retry and exit completion'
} catch {
    ($_ | Format-List * -Force | Out-String) + [Environment]::NewLine + $_.Exception.ToString() | Set-Content -LiteralPath (Join-Path $diagnostics 'parent-error.txt') -Encoding UTF8
    throw
} finally {
    # Stop only fixture-owned children before removing their state directory.
    $allEnded = $true
    foreach ($workerInfo in $workers) {
        try {
            if (-not $workerInfo.Process.HasExited) { $workerInfo.Process.Kill() }
            $ended = $workerInfo.Process.WaitForExit(10000)
            if (-not $ended) { $allEnded = $false }
            $exitStatus = $null
            if ($ended) { $workerInfo.Process.WaitForExit(); $exitStatus = $workerInfo.Process.ExitCode }
            Write-WorkerEvent @{ Event = 'cleanup'; Utc = [DateTime]::UtcNow.ToString('o'); Role = $workerInfo.Role; PID = $workerInfo.Process.Id; Engine = $workerInfo.Engine; WaitForExit = $ended; ExitCode = $exitStatus }
        } catch { $allEnded = $false; $_.Exception.ToString() | Add-Content -LiteralPath (Join-Path $diagnostics 'cleanup-error.txt') -Encoding UTF8 }
    }
    Get-ChildItem -LiteralPath $Directory -Force | Select-Object Name,Length,CreationTimeUtc,LastWriteTimeUtc | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $diagnostics 'inventory.json') -Encoding UTF8
    foreach ($name in $names) {
        try {
            $snapshot = Read-ProtocolState $Directory $name
            @{ Name = $name; Length = $snapshot.Length; Prefix = $snapshot.Substring(0, [Math]::Min(80, $snapshot.Length)); Utc = [DateTime]::UtcNow.ToString('o') } | ConvertTo-Json -Compress | Add-Content -LiteralPath (Join-Path $diagnostics 'last-states.jsonl') -Encoding UTF8
        } catch { $_.Exception.ToString() | Add-Content -LiteralPath (Join-Path $diagnostics 'snapshot-error.txt') -Encoding UTF8 }
    }
    foreach ($workerInfo in $workers) { $workerInfo.Process.Dispose() }
    if ($allEnded) { Remove-Item $Directory -Recurse -Force -ErrorAction SilentlyContinue }
    else { Write-Warning "Fixture state retained because child termination was not confirmed: $Directory" }
}
