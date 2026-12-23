[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishedBinary,
    [Parameter(Mandatory)][string]$TargetPath,
    [Parameter(Mandatory)][string]$ExpectedSHA256,
    [Parameter(Mandatory)][long]$ExpectedSize,
    [Parameter(Mandatory)][string]$ExpectedVersion,
    [Parameter(Mandatory)][string]$ApplicationId,
    [Parameter(Mandatory)][int]$ParentId
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$backup = $null
$replacementStarted = $false
$child = $null
try {
    if ($ExpectedVersion -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or $ExpectedSHA256 -notmatch '^[a-fA-F0-9]{64}$' -or $ExpectedSize -le 0 -or $ExpectedSize -gt 536870912) { throw 'Invalid update contract' }
    $source = Get-Item -LiteralPath $PublishedBinary
    $target = Get-Item -LiteralPath $TargetPath
    if ($source.FullName -eq $target.FullName -or $target.Extension -ne '.exe') { throw 'Invalid target' }
    if ($source.Length -ne $ExpectedSize -or (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash -ne $ExpectedSHA256) { throw 'Update size/digest mismatch' }
    $oldVersion = $target.VersionInfo.ProductVersion.Split('+')[0]
    $newVersion = $source.VersionInfo.ProductVersion.Split('+')[0]
    if ($newVersion -ne $ExpectedVersion -or [version]$newVersion -le [version]$oldVersion -or $source.VersionInfo.ProductName -ne $ApplicationId) { throw 'Foreign or stale executable' }
    $oldSignature = Get-AuthenticodeSignature -LiteralPath $target.FullName
    $newSignature = Get-AuthenticodeSignature -LiteralPath $source.FullName
    if ($oldSignature.Status -eq 'Valid') {
        if ($newSignature.Status -ne 'Valid' -or $oldSignature.SignerCertificate.Thumbprint -ne $newSignature.SignerCertificate.Thumbprint) { throw 'Signing identity changed' }
    } elseif ($oldSignature.Status -ne 'NotSigned' -or $newSignature.Status -ne 'NotSigned') { throw 'Invalid or changed signing identity' }
    $parent = Get-Process -Id $ParentId -ErrorAction SilentlyContinue
    if ($null -ne $parent) {
        if ($parent.Path -ne $target.FullName) { throw 'Unexpected parent process' }
        if (-not $parent.WaitForExit(120000)) { throw 'Application has not completed controlled shutdown; update cancelled' }
    }
    # Stage beside the installed EXE so replacement and rollback stay on its volume.
    $staged = $target.FullName + '.' + [guid]::NewGuid().ToString('N') + '.new'
    Copy-Item -LiteralPath $source.FullName -Destination $staged
    if ((Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash -ne $ExpectedSHA256) { throw 'Staged digest mismatch' }
    $backup = $target.FullName + '.' + [guid]::NewGuid().ToString('N') + '.backup'
    [IO.File]::Replace($staged, $target.FullName, $backup)
    $replacementStarted = $true
    # Launch unelevated through Explorer so startup/single-instance identities remain unchanged.
    $shell = New-Object -ComObject Shell.Application
    $shell.ShellExecute($target.FullName, '', $target.DirectoryName, 'open', 1)
    Start-Sleep -Seconds 5
    $running = @(Get-Process -Name $target.BaseName -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target.FullName })
    if ($running.Count -eq 0) { throw 'Updated executable did not stay running' }
    Remove-Item -LiteralPath $backup -ErrorAction SilentlyContinue
    Write-Host "Updated $ApplicationId to $ExpectedVersion at $($target.FullName)"
} catch {
    if ($replacementStarted -and $backup -and (Test-Path -LiteralPath $backup)) {
        Copy-Item -LiteralPath $backup -Destination $TargetPath -Force
        $shell = New-Object -ComObject Shell.Application
        $shell.ShellExecute($TargetPath, '', (Split-Path $TargetPath), 'open', 1)
    }
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.MessageBox]::Show($_.Exception.Message, 'Update could not be installed') | Out-Null
    exit 1
}
