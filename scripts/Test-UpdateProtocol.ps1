[CmdletBinding()]
param([switch]$InteractiveUac)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$root = Join-Path ([IO.Path]::GetTempPath()) ('update-protocol-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $root | Out-Null
function Wait-State([string]$path, [string]$pattern, [int]$seconds = 100) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    do {
        if ((Test-Path $path) -and [IO.File]::ReadAllText($path).Trim() -like $pattern) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $pattern at $path"
}
try {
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
  File.WriteAllText(exe+".context",context); File.WriteAllText(exe+".version",v);
  while(!File.Exists(exe+"."+Environment.ProcessId+".exit")) Thread.Sleep(50);
 }
}
'@ | Set-Content (Join-Path $fixture 'Program.cs')
    foreach ($version in @('1.0.0','1.0.1')) {
        & dotnet publish (Join-Path $fixture 'Fixture.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true "-p:Version=$version" -o (Join-Path $root $version)
        if ($LASTEXITCODE -ne 0) { throw 'Fixture publish failed' }
    }
    foreach ($scenario in @('reject-preflight', 'save-failure', 'success-context', 'rollback-context')) {
        $case = Join-Path $root $scenario; $session = Join-Path $case 'session'; New-Item -ItemType Directory $session -Force | Out-Null
        $target = Join-Path $case 'UpdateFixture.exe'; Copy-Item (Join-Path $root '1.0.0/UpdateFixture.exe') $target
        $binary = Join-Path $session 'UpdateFixture.exe'; Copy-Item (Join-Path $root '1.0.1/UpdateFixture.exe') $binary
        $parent = Start-Process $target -PassThru
        Wait-State "$target.version" '1.0.0'; $context = [IO.File]::ReadAllText("$target.context")
        if ($scenario -eq 'rollback-context') { [IO.File]::WriteAllText("$target.fail-new", '') }
        $hash = (Get-FileHash $binary -Algorithm SHA256).Hash
        if ($scenario -eq 'reject-preflight') { $hash = '0' * 64 }
        $helperArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $repo 'Updates/Apply-Update.ps1'),'-PublishedBinary',$binary,'-TargetPath',$target,'-ExpectedSHA256',$hash,'-ExpectedSize',(Get-Item $binary).Length.ToString(),'-ExpectedVersion','1.0.1','-ApplicationId','UpdateFixture','-ParentId',$parent.Id.ToString(),'-SessionDirectory',$session)
        @{ arguments = $helperArgs; target = $target } | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $session 'request.json')
        $launchArgs = @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $repo 'Updates/Launch-Update.ps1'),'-SessionDirectory',$session)
        if (-not $InteractiveUac) { $launchArgs += '-AlreadyElevated' }
        $quoted = @($launchArgs | ForEach-Object { '"' + $_ + '"' }) -join ' '
        $launcher = Start-Process powershell.exe -ArgumentList $quoted -PassThru
        $status = Join-Path $session 'helper.state'
        if ($scenario -eq 'reject-preflight') {
            Wait-State $status 'failed:*'; if ($parent.HasExited) { throw 'Preflight rejection stopped parent' }
        } else {
            Wait-State $status 'ready'
            if ($scenario -eq 'save-failure') {
                [IO.File]::WriteAllText((Join-Path $session 'app.state'), 'abort')
                Wait-State $status 'failed:*'; if ($parent.HasExited) { throw 'Save failure stopped parent' }
            } else {
                [IO.File]::WriteAllText((Join-Path $session 'app.state'), 'commit')
                [IO.File]::WriteAllText("$target.$($parent.Id).exit", '')
                if (-not $parent.WaitForExit(10000)) { throw 'Fixture did not exit gracefully' }
                Wait-State $status $(if ($scenario -eq 'success-context') { 'done' } else { 'failed:*' })
                $expectedVersion = if ($scenario -eq 'success-context') { '1.0.1' } else { '1.0.0' }
                if ([IO.File]::ReadAllText("$target.version") -ne $expectedVersion -or [IO.File]::ReadAllText("$target.context") -ne $context) { throw 'Restart version/SID/elevation/LocalAppData mismatch' }
            }
        }
        if (-not $parent.HasExited) { [IO.File]::WriteAllText("$target.$($parent.Id).exit", ''); $null = $parent.WaitForExit(10000) }
        Get-Process UpdateFixture -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target } | ForEach-Object { [IO.File]::WriteAllText("$target.$($_.Id).exit", ''); $null = $_.WaitForExit(10000) }
        if (-not $launcher.WaitForExit(30000)) { throw 'Companion failed to clean up' }
        if (Test-Path $session) { throw 'Payload session leaked' }
        Write-Host "PASS native: $scenario"
    }
} finally { Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue }
