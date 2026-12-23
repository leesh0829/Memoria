[CmdletBinding()]
param([switch]$InteractiveUac)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $repo 'Updates/StateProtocol.ps1')
& (Join-Path $PSScriptRoot 'Test-StateProtocol.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('update-protocol-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $root | Out-Null
function Wait-State([string]$path, [string]$pattern, [int]$seconds = 100) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        $observed = Read-ProtocolState (Split-Path $path) ([IO.Path]::GetFileName($path))
        if ($observed -like $pattern) { return }
        if ($observed.StartsWith('failed:')) { throw "Unexpected helper rejection waiting for ${pattern}: $observed" }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $pattern at $path; last message=[$observed]"
}
try {
  $helper = Join-Path $repo 'Updates/Apply-Update.ps1'
  # Load only the exact production hash function, without running a transaction.
  $tokens = $null; $parseErrors = $null
  $ast = [Management.Automation.Language.Parser]::ParseFile([IO.Path]::GetFullPath($helper), [ref]$tokens, [ref]$parseErrors)
  if ($parseErrors.Count -ne 0) { throw 'Production helper parse failed' }
  $definitions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-DesktopUpdateSha256' }, $false))
  if ($definitions.Count -ne 1) { throw 'Expected exactly one production SHA-256 function' }
  . ([scriptblock]::Create($definitions[0].Extent.Text))
  $knownFile = Join-Path $root 'known-hash.bin'
  [IO.File]::WriteAllBytes($knownFile, [Text.Encoding]::ASCII.GetBytes('abc'))
  $actual = @(Get-DesktopUpdateSha256 $knownFile)
  if ($actual.Count -ne 1 -or $actual[0] -isnot [string] -or $actual[0] -cne 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad' -or $actual[0] -cnotmatch '^[0-9a-f]{64}$') { throw 'Production SHA-256 known-byte digest/output mismatch' }
  # Successful hashing must close its file handle, and a denied open must throw.
  $exclusive = [IO.FileStream]::new($knownFile, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
  try {
    $denied = $false
    try { $null = Get-DesktopUpdateSha256 $knownFile } catch { $denied = $true }
    if (-not $denied) { throw 'Production SHA-256 accepted a denied file open' }
  } finally { $exclusive.Dispose() }
  if ((Get-DesktopUpdateSha256 $knownFile) -cne $actual[0]) { throw 'Production SHA-256 failed after denied open' }
  [IO.File]::WriteAllBytes($knownFile, [byte[]]@())
  if ((Get-DesktopUpdateSha256 $knownFile) -cne 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855') { throw 'Production SHA-256 empty-file digest mismatch' }
  Remove-Item -LiteralPath $knownFile -Force
  Write-Output 'Production SHA-256: known-byte/empty digests, canonical single output and file-handle cleanup PASS'
    $fixture = Join-Path $root 'fixture'; New-Item -ItemType Directory $fixture | Out-Null
    @'
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>UpdateFixture</AssemblyName><Product>UpdateFixture</Product><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>
'@ | Set-Content (Join-Path $fixture 'Fixture.csproj')
    @'
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Reflection;
class Program {
 [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenProcessToken(IntPtr p,uint access,out IntPtr t);
 [DllImport("advapi32.dll",SetLastError=true)] static extern bool GetTokenInformation(IntPtr t,int cls,out int value,int length,out int returned);
 [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr p);
 static void Main() {
  var exe=Environment.ProcessPath!; var v=Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
  if(v=="1.0.1" && File.Exists(exe+".fail-new")) return;
  if(!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle,8,out var token)) throw new Exception("token");
  if(!GetTokenInformation(token,20,out var elevated,4,out _)) throw new Exception("elevation"); CloseHandle(token);
  var context=WindowsIdentity.GetCurrent().User!.Value+"|"+elevated+"|"+Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
  var evidence = System.Text.Json.JsonSerializer.Serialize(new { pid=Environment.ProcessId, nonce=Guid.NewGuid().ToString("N"), context, version=v });
  File.WriteAllText(exe+"."+Environment.ProcessId+".evidence",evidence);
  File.WriteAllText(exe+".context",context); File.WriteAllText(exe+".version",v);
  while(!File.Exists(exe+"."+Environment.ProcessId+".exit")) Thread.Sleep(50);
 }
}
'@ | Set-Content (Join-Path $fixture 'Program.cs')
    foreach ($version in @('1.0.0','1.0.1')) {
        & dotnet publish (Join-Path $fixture 'Fixture.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true "-p:Version=$version" -o (Join-Path $root $version)
        if ($LASTEXITCODE -ne 0) { throw 'Fixture publish failed' }
    }
    foreach ($scenario in @('reject-preflight', 'save-failure', 'success-context', 'exit-interleaving', 'rollback-context')) {
        $case = Join-Path $root $scenario; $session = Join-Path $case 'session'; New-Item -ItemType Directory $session -Force | Out-Null
        $target = Join-Path $case 'UpdateFixture.exe'; Copy-Item (Join-Path $root '1.0.0/UpdateFixture.exe') $target
        $binary = Join-Path $session 'UpdateFixture.exe'; Copy-Item (Join-Path $root '1.0.1/UpdateFixture.exe') $binary
        $sourceVersion = (Get-Item $binary).VersionInfo.ProductVersion.Split('+')[0]
        $installedVersion = (Get-Item $target).VersionInfo.ProductVersion.Split('+')[0]
        $sourceSignature = (Get-AuthenticodeSignature $binary).Status
        $installedSignature = (Get-AuthenticodeSignature $target).Status
        Write-Host "Fixture preflight $scenario old=$installedVersion new=$sourceVersion oldSignature=$installedSignature newSignature=$sourceSignature"
        if ($sourceVersion -ne '1.0.1' -or $installedVersion -ne '1.0.0') { throw 'Fixture build produced unexpected versions' }
        $parent = Start-Process $target -PassThru
        Wait-State "$target.version" '1.0.0'; $context = [IO.File]::ReadAllText("$target.context")
        $initialEvidence = [IO.File]::ReadAllText("$target.$($parent.Id).evidence") | ConvertFrom-Json
        $originalHash = (Get-DesktopUpdateSha256 $target)
        if ($scenario -eq 'rollback-context') { [IO.File]::WriteAllText("$target.fail-new", '') }
        $hash = (Get-DesktopUpdateSha256 $binary)
        if ($scenario -eq 'reject-preflight') { $hash = '0' * 64 }
        $helperArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $repo 'Updates/Apply-Update.ps1'),'-PublishedBinary',$binary,'-TargetPath',$target,'-ExpectedSHA256',$hash,'-ExpectedSize',(Get-Item $binary).Length.ToString(),'-ExpectedVersion','1.0.1','-ApplicationId','UpdateFixture','-ParentId',$parent.Id.ToString(),'-SessionDirectory',$session)
        if ($scenario -eq 'exit-interleaving') { $helperArgs += '-TestReadBarrier' }
        if ($scenario -in @('reject-preflight', 'save-failure')) {
            if ($sourceSignature -ne 'NotSigned' -or $installedSignature -ne 'NotSigned') { throw 'Expected unsigned native fixture binaries' }
            $unsuitableModules = Join-Path $case 'unsuitable-module-discovery'
            New-Item -ItemType Directory $unsuitableModules | Out-Null
            $invocationFile = Join-Path $session 'security-invocation.json'
            @{ helper = (Join-Path $repo 'Updates/Apply-Update.ps1'); modulePath = $unsuitableModules; parameters = @{
                PublishedBinary = $binary; TargetPath = $target; ExpectedSHA256 = $hash; ExpectedSize = (Get-Item $binary).Length;
                ExpectedVersion = '1.0.1'; ApplicationId = 'UpdateFixture'; ParentId = $parent.Id; SessionDirectory = $session
            } } | ConvertTo-Json -Depth 5 | Set-Content $invocationFile
            $probe = Join-Path $session 'security-probe.ps1'
@'
param([Parameter(Mandatory)][string]$InvocationFile)
$ErrorActionPreference = 'Stop'
# Load only unrelated fixture prerequisites before hiding discovery. Security is
# deliberately absent so the actual helper must select its own inbox manifest.
Import-Module (Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Management/Microsoft.PowerShell.Management.psd1') -ErrorAction Stop
Import-Module (Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Utility/Microsoft.PowerShell.Utility.psd1') -ErrorAction Stop
$invocation = [IO.File]::ReadAllText($InvocationFile) | ConvertFrom-Json
$parameters = @{}
foreach ($property in $invocation.parameters.PSObject.Properties) { $parameters[$property.Name] = $property.Value }
Remove-Module Microsoft.PowerShell.Security -Force -ErrorAction SilentlyContinue
$env:PSModulePath = [string]$invocation.modulePath
[IO.File]::WriteAllText((Join-Path $parameters.SessionDirectory 'modulepath-probe.state'), $env:PSModulePath)
& $invocation.helper @parameters
'@ | Set-Content $probe
            $helperArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$probe,'-InvocationFile',$invocationFile)
        }
        @{ arguments = $helperArgs; target = $target } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $session 'request.json')
        $launchArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $repo 'Updates/Launch-Update.ps1'),'-SessionDirectory',$session)
        if (-not $InteractiveUac) { $launchArgs += '-AlreadyElevated' }
        $quoted = @($launchArgs | ForEach-Object { '"' + $_ + '"' }) -join ' '
        $launcher = Start-Process powershell.exe -ArgumentList $quoted -PassThru
        $status = Join-Path $session 'helper.state'
        if ($scenario -in @('reject-preflight', 'save-failure')) {
            Wait-State (Join-Path $session 'modulepath-probe.state') $unsuitableModules
            Write-Host "Native signature probe: $scenario uses deliberately unsuitable discovery path $unsuitableModules"
        }
        if ($scenario -eq 'reject-preflight') {
            Wait-State $status 'failed:Update size/digest mismatch'; if ($parent.HasExited) { throw 'Preflight rejection stopped parent' }
        } else {
            Wait-State $status 'ready'
            if ($scenario -eq 'save-failure') {
                Publish-ProtocolState $session 'app.state' 'abort'
                Wait-State $status 'failed:*'; if ($parent.HasExited) { throw 'Save failure stopped parent' }
            } else {
                if ($scenario -eq 'exit-interleaving') { Wait-State (Join-Path $session 'read-barrier.state') 'observed' }
                Publish-ProtocolState $session 'app.state' 'commit'
                [IO.File]::WriteAllText("$target.$($parent.Id).exit", '')
                if (-not $parent.WaitForExit(10000)) { throw 'Fixture did not exit gracefully' }
                if ($scenario -eq 'exit-interleaving') { Publish-ProtocolState $session 'release-read.state' 'release' }
                Wait-State $status $(if ($scenario -ne 'rollback-context') { 'done' } else { 'failed:*' })
                $expectedVersion = if ($scenario -ne 'rollback-context') { '1.0.1' } else { '1.0.0' }
                $live = @(Get-Process UpdateFixture -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target -and -not $_.HasExited })
                if ($live.Count -ne 1 -or $live[0].Id -eq $parent.Id) { throw 'No unique new live replacement/rollback PID' }
                $newPid = $live[0].Id
                $evidence = [IO.File]::ReadAllText("$target.$newPid.evidence") | ConvertFrom-Json
                if ($evidence.pid -ne $newPid -or $evidence.nonce -eq $initialEvidence.nonce -or $evidence.context -ne $context -or $evidence.version -ne $expectedVersion) { throw 'Fresh restart context/version/nonce proof failed' }
                $diskVersion = (Get-Item $target).VersionInfo.ProductVersion.Split('+')[0]
                $diskHash = (Get-DesktopUpdateSha256 $target)
                $expectedHash = if ($scenario -eq 'rollback-context') { $originalHash } else { $hash }
                if ($diskVersion -ne $expectedVersion -or $diskHash -ne $expectedHash) { throw 'On-disk restore/replacement version/hash mismatch' }
                if ($scenario -eq 'rollback-context' -and (Read-ProtocolState $session 'launch.state') -ne 'rollback-running') { throw 'Rollback was not acknowledged' }
                if ([IO.File]::ReadAllText("$target.version") -ne $expectedVersion -or [IO.File]::ReadAllText("$target.context") -ne $context) { throw 'Restart version/SID/elevation/LocalAppData mismatch' }
            }
        }
        if (-not $parent.HasExited) { [IO.File]::WriteAllText("$target.$($parent.Id).exit", ''); $null = $parent.WaitForExit(10000) }
        Get-Process UpdateFixture -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target } | ForEach-Object { [IO.File]::WriteAllText("$target.$($_.Id).exit", ''); $null = $_.WaitForExit(10000) }
        if (-not $launcher.WaitForExit(30000)) { throw 'Companion failed to clean up' }
        if (Test-Path $session) { throw 'Payload session leaked' }
        Write-Host "PASS native: $scenario"
    }
 } catch {
    $reason = $_ | Out-String
    Write-Host "Native fixture failure: $reason"
    $diagnostics = Join-Path $repo '.update-test-diagnostics'
    New-Item -ItemType Directory $diagnostics -Force | Out-Null
    $reason | Set-Content (Join-Path $diagnostics 'failure.txt')
    Get-ChildItem $root -Recurse -File | Where-Object { $_.Extension -in @('.state','.json','.version','.context','.evidence','.log') } | ForEach-Object {
        try {
            $relative = $_.FullName.Substring($root.Length + 1).Replace('\','_').Replace('/','_')
            Copy-Item $_.FullName (Join-Path $diagnostics $relative)
        } catch { Write-Warning "Could not preserve diagnostic $($_.Exception.Message)" }
    }
    throw
} finally {
    # Never leave disposable fixture processes behind on a failing CI assertion.
    Get-Process UpdateFixture -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$root*" } | ForEach-Object {
        [IO.File]::WriteAllText("$($_.Path).$($_.Id).exit", ''); $null = $_.WaitForExit(10000)
    }
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
}
