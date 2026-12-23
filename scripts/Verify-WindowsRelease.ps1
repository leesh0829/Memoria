[CmdletBinding()]
param([string]$PublishDirectory = 'publish')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot -Parent
Push-Location $repoRoot
try {
    [xml]$project = Get-Content 'src/Memoria.App/Memoria.App.csproj' -Raw
    $version = $project.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') { throw 'Only stable numeric versions can be published' }
    if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -ne "v$version") { throw 'Tag must match source version' }
    $exe = Get-Item (Join-Path $PublishDirectory 'Memoria.exe')
    if ($exe.Length -le 0 -or $exe.Length -gt 536870912 -or $exe.VersionInfo.ProductName -ne 'Memoria' -or $exe.VersionInfo.ProductVersion.Split('+')[0] -ne $version) { throw 'Invalid published identity/size/version' }
    Add-Type -AssemblyName System.Drawing
    $icon = [Drawing.Icon]::ExtractAssociatedIcon($exe.FullName)
    if ($null -eq $icon) { throw 'Published executable has no icon' }; $icon.Dispose()
    foreach ($scriptPath in @('Updates/Apply-Update.ps1', 'Updates/Launch-Update.ps1', 'Updates/StateProtocol.ps1', 'scripts/Test-UpdateProtocol.ps1', 'scripts/Test-StateProtocol.ps1', 'scripts/Install-Memoria.ps1')) {
        $parseErrors = $null; $tokens = $null
        [Management.Automation.Language.Parser]::ParseFile((Join-Path $repoRoot $scriptPath), [ref]$tokens, [ref]$parseErrors) | Out-Null
        if ($parseErrors.Count -gt 0) { throw "PowerShell parse failure: $parseErrors" }
    }
    $manifest = [ordered]@{
        applicationId = 'Memoria'; version = $version
        assetUrl = "https://github.com/leesh0829/Memoria/releases/download/v$version/Memoria.exe"
        sha256 = (Get-FileHash $exe.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        size = $exe.Length
        releaseUrl = "https://github.com/leesh0829/Memoria/releases/tag/v$version"
        format = 'exe'
    }
    $manifest | ConvertTo-Json | Set-Content (Join-Path $PublishDirectory 'update-windows.json') -Encoding utf8
} finally { Pop-Location }
