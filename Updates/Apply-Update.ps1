[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishedBinary,
    [Parameter(Mandatory)][string]$TargetPath,
    [Parameter(Mandatory)][string]$ExpectedSHA256,
    [Parameter(Mandatory)][long]$ExpectedSize,
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory)][string]$ApplicationId,
    [Parameter(Mandatory)][int]$ParentId,
    [Parameter(Mandatory)][string]$SessionDirectory,
    [switch]$TestReadBarrier
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$backup = $null
$replacementStarted = $false
$staged = $null
. (Join-Path $PSScriptRoot 'StateProtocol.ps1')
# Stream the pinned payload through SHA-256 without optional cmdlet autoloading.
function Get-DesktopUpdateSha256([string]$Value) {
  $hash = $null
  $stream = $null
  try {
    $hash = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.FileStream]::new($Value, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $digest = $hash.ComputeHash($stream)
    return [BitConverter]::ToString($digest).Replace('-', '').ToLowerInvariant()
  } finally {
    try { if ($stream) { $stream.Dispose() } }
    finally { if ($hash) { $hash.Dispose() } }
  }
}
function Read-State([string]$name) { return Read-ProtocolState $SessionDirectory $name }
function Write-State([string]$name, [string]$value) { Publish-ProtocolState $SessionDirectory $name $value }
function Request-Restart([string]$command) {
    Write-State 'launch.command' $command
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $state = Read-State 'launch.state'
        if ($state -eq "${command}-running") { return }
        if ($state -eq "${command}-failed") { throw 'Original-user launcher reported startup failure' }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Original-user launcher did not acknowledge restart'
}
try {
    if ($ExpectedVersion -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or $ExpectedSHA256 -notmatch '^[a-fA-F0-9]{64}$' -or $ExpectedSize -le 0 -or $ExpectedSize -gt 536870912) { throw 'Invalid update contract' }
    $source = Get-Item -LiteralPath $PublishedBinary
    $target = Get-Item -LiteralPath $TargetPath
    if ($source.FullName -eq $target.FullName -or $target.Extension -ne '.exe') { throw 'Invalid target' }
    if ($source.Length -ne $ExpectedSize -or (Get-DesktopUpdateSha256 $source.FullName) -ne $ExpectedSHA256) { throw 'Update size/digest mismatch' }
    $oldVersion = $target.VersionInfo.ProductVersion.Split('+')[0]
    $newVersion = $source.VersionInfo.ProductVersion.Split('+')[0]
    if ($newVersion -ne $ExpectedVersion -or [version]$newVersion -le [version]$oldVersion -or $source.VersionInfo.ProductName -ne $ApplicationId) { throw 'Foreign or stale executable' }
    # Resolve only this host's inbox implementation; inherited module discovery
    # must not select another runtime's Security module. Missing/failed import fails closed.
    Import-Module -Name (Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Security/Microsoft.PowerShell.Security.psd1') -Force -ErrorAction Stop
    $oldSignature = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $target.FullName
    $newSignature = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $source.FullName
    if ($oldSignature.Status -eq 'Valid') {
        if ($newSignature.Status -ne 'Valid' -or $oldSignature.SignerCertificate.Thumbprint -ne $newSignature.SignerCertificate.Thumbprint) { throw 'Signing identity changed' }
    } elseif ($oldSignature.Status -ne 'NotSigned' -or $newSignature.Status -ne 'NotSigned') { throw 'Invalid or changed signing identity' }
    $parent = Get-Process -Id $ParentId -ErrorAction Stop
    if ($parent.Path -ne $target.FullName) { throw 'Unexpected parent process' }
    # Complete identity/signature/digest and destination staging BEFORE readiness.
    $staged = $target.FullName + '.' + [guid]::NewGuid().ToString('N') + '.new'
    Copy-Item -LiteralPath $source.FullName -Destination $staged
    if ((Get-DesktopUpdateSha256 $staged) -ne $ExpectedSHA256) { throw 'Staged digest mismatch' }
    Write-State 'helper.state' 'ready'
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    $exitApproved = $false
    do {
        $state = Read-State 'app.state'
        if ($state -eq 'abort') { throw 'Application cancelled update or could not save' }
        if ($TestReadBarrier) {
            # Native fault test forces commit+exit after this initial state snapshot.
            Write-State 'read-barrier.state' 'observed'
            $barrierDeadline = [DateTime]::UtcNow.AddSeconds(15)
            while ((Read-State 'release-read.state') -ne 'release') {
                if ([DateTime]::UtcNow -ge $barrierDeadline) { throw 'Test read barrier timed out' }
                Start-Sleep -Milliseconds 20
            }
            $TestReadBarrier = $false
        }
        if ($parent.HasExited) {
            # A commit or abort may have been published after the pre-exit snapshot.
            $state = Read-State 'app.state'
            if ($state -eq 'abort') { throw 'Application cancelled update or could not save' }
            if ($state -eq 'commit') { $exitApproved = $true; break }
            throw 'Application exited without shutdown approval'
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if (-not $exitApproved) { throw 'Controlled shutdown timed out' }
    $backup = $target.FullName + '.' + [guid]::NewGuid().ToString('N') + '.backup'
    [IO.File]::Replace($staged, $target.FullName, $backup)
    $replacementStarted = $true
    Request-Restart 'new'
    Remove-Item -LiteralPath $backup -ErrorAction SilentlyContinue
    Write-State 'helper.state' 'done'
} catch {
    $failure = $_.Exception.Message
    try {
        if ($replacementStarted -and $backup -and (Test-Path -LiteralPath $backup)) {
            Copy-Item -LiteralPath $backup -Destination $TargetPath -Force
            Request-Restart 'rollback'
            Remove-Item -LiteralPath $backup -ErrorAction SilentlyContinue
        }
    } catch { $failure += '; rollback failed: ' + $_.Exception.Message }
    Write-State 'helper.state' ('failed:' + $failure)
    exit 1
} finally {
    if ($staged -and (Test-Path -LiteralPath $staged)) { Remove-Item -LiteralPath $staged -Force -ErrorAction SilentlyContinue }
}
