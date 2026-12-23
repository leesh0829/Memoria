[CmdletBinding()]
param([Parameter(Mandatory)][string]$SessionDirectory, [switch]$AlreadyElevated)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# This companion is started directly by the application WITHOUT elevation. It retains
# the initiating user's token/environment even when UAC uses another administrator.
. (Join-Path $PSScriptRoot 'StateProtocol.ps1')
function Read-State([string]$name) { return Read-ProtocolState $SessionDirectory $name }
function Write-State([string]$name, [string]$value) { Publish-ProtocolState $SessionDirectory $name $value }
$helperProcess = $null
try {
    $request = [IO.File]::ReadAllText((Join-Path $SessionDirectory 'request.json')) | ConvertFrom-Json
    $quoted = @($request.arguments | ForEach-Object { '"' + $_.Replace('"', '\"') + '"' }) -join ' '
    if ($AlreadyElevated) {
        $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Native CI mode requires an already elevated process' }
        $helperProcess = Start-Process powershell.exe -ArgumentList $quoted -PassThru
    } else { $helperProcess = Start-Process powershell.exe -Verb RunAs -ArgumentList $quoted -PassThru }
    $deadline = [DateTime]::UtcNow.AddMinutes(4)
    $lastCommand = ''
    do {
        $state = Read-State 'helper.state'
        if ($state -eq 'done' -or $state.StartsWith('failed:')) { break }
        if ($helperProcess.HasExited) {
            # The helper may have published completion between our last read and exit.
            $state = Read-State 'helper.state'
            if ($state -eq 'done' -or $state.StartsWith('failed:')) { break }
            throw 'Installer exited without a completion acknowledgement'
        }
        $command = Read-State 'launch.command'
        if ($command -and $command -ne $lastCommand) {
            $lastCommand = $command
            if ($command -notin @('new', 'rollback')) { throw 'Invalid restart command' }
            try {
                # Do not use Shell.Application from the elevated helper. Both normal
                # and rollback launches inherit THIS original-user process token.
                $child = Start-Process -FilePath $request.target -WorkingDirectory (Split-Path $request.target) -PassThru
                Start-Sleep -Seconds 5
                if ($child.HasExited) { throw 'Replacement exited during startup' }
                Write-State 'launch.state' "${command}-running"
            } catch { Write-State 'launch.state' "${command}-failed" }
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($state -ne 'done' -and -not $state.StartsWith('failed:')) { throw 'Update companion deadline exceeded' }
} catch {
    Write-State 'app.state' 'abort'
    Write-State 'helper.state' ('failed:' + $_.Exception.Message)
} finally {
    # Never delete a helper's active staged source. Bound lifetime, then clean the
    # full successful/rejected payload rather than retaining 512 MiB per update.
    if ($null -ne $helperProcess -and -not $helperProcess.HasExited) { $null = $helperProcess.WaitForExit(150000) }
    if ($null -eq $helperProcess -or $helperProcess.HasExited) {
        # Leave tiny protocol files briefly so a still-running application can read failure.
        Get-ChildItem -LiteralPath $SessionDirectory -Filter '*.exe' | Remove-Item -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 10
        Remove-Item -LiteralPath $SessionDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }
}
