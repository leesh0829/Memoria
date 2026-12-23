[CmdletBinding()]
param([string]$Directory, [ValidateSet('main','writer','reader','lock')][string]$Worker = 'main')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../Updates/StateProtocol.ps1')
$names = @('app.state','launch.state','helper.state')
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
            $value = Read-ProtocolState $Directory $name
            if (-not $value -and $seen.ContainsKey($name)) { throw "Published state disappeared: $name" }
            if ($value) { $seen[$name] = $true }
            if ($value -and $value -notmatch '^([0-9]+):x{8192}$') { throw "Partial publication: $name" }
            if (-not $value.StartsWith('200:')) { $allFinal = $false }
        }
        if ($allFinal) { exit 0 }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Final commit/launch/completion message was lost'
}
if ($Worker -eq 'lock') {
    # Deliberately deny rename; a publisher must recover after this transient lock.
    $lock = [IO.FileStream]::new((Join-Path $Directory 'locked.state'), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try { Publish-ProtocolState $Directory 'lock.ready' 'ready'; Start-Sleep -Milliseconds 400 } finally { $lock.Dispose() }
    exit 0
}
$Directory = Join-Path ([IO.Path]::GetTempPath()) ('state-protocol-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $Directory | Out-Null
function Start-Worker([string]$role) {
    $arguments = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$PSCommandPath,'-Directory',$Directory,'-Worker',$role)
    $quoted = @($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    # Exercise this host's binder/runtime in every worker, including pwsh CI.
    $engine = if ($PSVersionTable.PSEdition -eq 'Desktop') { Join-Path $PSHOME 'powershell.exe' } else { Join-Path $PSHOME 'pwsh.exe' }
    return Start-Process $engine -ArgumentList $quoted -PassThru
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
    Publish-ProtocolState $Directory 'locked.state' 'old'
    $locker = Start-Worker 'lock'
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    while ((Read-ProtocolState $Directory 'lock.ready') -ne 'ready') {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Lock fixture did not start' }; Start-Sleep -Milliseconds 10
    }
    Publish-ProtocolState $Directory 'locked.state' 'new'
    if ((Read-ProtocolState $Directory 'locked.state') -ne 'new') { throw 'Transient rename retry failed' }
    if (-not $locker.WaitForExit(10000) -or $locker.ExitCode -ne 0) { throw 'Lock fixture failed' }
    $readers = @(Start-Worker 'reader'; Start-Worker 'reader'; Start-Worker 'reader')
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (@(Get-ChildItem $Directory -Filter 'reader.*.ready').Count -ne 3) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Concurrent readers did not initialize' }; Start-Sleep -Milliseconds 10
    }
    $writer = Start-Worker 'writer' 
    if (-not $writer.WaitForExit(60000) -or $writer.ExitCode -ne 0) { throw 'Concurrent publisher failed' }
    foreach ($reader in $readers) { if (-not $reader.WaitForExit(60000) -or $reader.ExitCode -ne 0) { throw 'Concurrent reader failed' } }
    foreach ($name in $names) { if ((Read-ProtocolState $Directory $name) -ne ('200:' + ('x' * 8192))) { throw 'Final publication missing after process exit' } }
    if (@(Get-ChildItem $Directory -Filter '.message-*').Count -ne 0) { throw 'Temporary messages leaked' }
    Write-Host 'PASS native: atomic concurrent publication/polling, transient sharing retry and exit completion'
} finally { Remove-Item $Directory -Recurse -Force -ErrorAction SilentlyContinue }
