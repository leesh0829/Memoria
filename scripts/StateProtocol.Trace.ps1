# NATIVE FIXTURE ONLY. Production loads Updates/StateProtocol.ps1, never this copy.
# Algorithm/deadlines are copied unchanged; opt-in diagnostics use stderr only.
$script:ProtocolTraceCounts = @{}
function Write-ProtocolTrace([string]$Operation, [string]$Phase, [string]$Branch, [string]$Path, $Lease, $Stream, $Record, [hashtable]$Details) {
    try {
        $key = $Operation + ':' + $Phase + ':' + $Branch
        if (-not $script:ProtocolTraceCounts.ContainsKey($key)) { $script:ProtocolTraceCounts[$key] = 0 }
        if ($script:ProtocolTraceCounts[$key] -ge 8) { return }
        $script:ProtocolTraceCounts[$key]++
        $chain = @()
        if ($Record) {
            $exception = $Record.Exception
            while ($exception -and $chain.Count -lt 8) {
                $text = $exception.Message
                $chain += @{ Type = $exception.GetType().FullName; HResult = $exception.HResult; Message = $text.Substring(0, [Math]::Min(512, $text.Length)) }
                $exception = $exception.InnerException
            }
        }
        $length = $null; $position = $null
        if ($Stream) { $length = $Stream.Length; $position = $Stream.Position }
        $entry = @{ Operation = $Operation; Phase = $Phase; Branch = $Branch; PID = $PID; Utc = [DateTime]::UtcNow.ToString('o'); Path = $Path; LeasePath = $Path + '.lock'; LeaseHeld = ($null -ne $Lease); Exists = [IO.File]::Exists($Path); StreamLength = $length; StreamPosition = $position; Exceptions = $chain; Details = $Details }
        if ($Record) {
            $recordText = ($Record | Format-List * -Force | Out-String)
            $entry.ErrorRecord = $recordText.Substring(0, [Math]::Min(2048, $recordText.Length))
        }
        $json = $entry | ConvertTo-Json -Compress -Depth 8
        [Console]::Error.WriteLine(('PROTOCOL_TRACE ' + $json.Substring(0, [Math]::Min(8192, $json.Length))))
    } catch {
        # Diagnostics cannot change protocol success/failure or emit pipeline values.
        [Console]::Error.WriteLine('PROTOCOL_TRACE diagnostic snapshot unavailable')
    }
}
# Files are complete immutable messages, published by same-directory atomic rename.
# Readers permit delete/rename; transient Windows sharing races get a bounded retry.
function Read-ProtocolState([string]$directory, [string]$name, [switch]$Trace) {
    $path = Join-Path $directory $name
    $deadline = [DateTime]::UtcNow.AddSeconds(2)
    do {
        $stream = $null; $reader = $null; $lease = $null
        $phase = 'lease-open'
        try {
            $lease = [IO.FileStream]::new($path + ".lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $phase = 'state-open'
            $stream = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            $phase = 'state-length'
            if ($stream.Length -gt 65536) { throw [IO.InvalidDataException]::new('Protocol message too large') }
            $phase = 'decode'
            $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
            if ($Trace) {
                $raw = $reader.ReadToEnd()
                $trimmed = $raw.Trim()
                if (-not $trimmed) {
                    $prefix = $raw.Substring(0, [Math]::Min(80, $raw.Length))
                    Write-ProtocolTrace 'read' $phase 'read-complete-falsey' $path $lease $stream $null @{ RawLength = $raw.Length; TrimmedLength = $trimmed.Length; Prefix = $prefix }
                }
                return $trimmed
            }
            return $reader.ReadToEnd().Trim()
        } catch {
            # Classify the actual exception; native PS5.1 typed catches selected a
            # not-found body for a real lease sharing IOException in retained CI.
            $actual = $_.Exception
            while (($actual -is [Management.Automation.RuntimeException] -or $actual -is [Reflection.TargetInvocationException]) -and $actual.InnerException) { $actual = $actual.InnerException }
            if ($Trace) { Write-ProtocolTrace 'read' $phase ('actual-' + $actual.GetType().Name) $path $lease $stream $_ @{} }
            if ($actual -is [IO.FileNotFoundException] -or $actual -is [IO.DirectoryNotFoundException]) { return '' }
            if ($actual -is [IO.InvalidDataException]) { throw }
            if ($actual -is [IO.IOException] -or $actual -is [UnauthorizedAccessException]) {
                if ([DateTime]::UtcNow -ge $deadline) { throw }
            } else { throw }
        } finally { if ($reader) { $reader.Dispose() }; if ($stream) { $stream.Dispose() }; if ($lease) { $lease.Dispose() } }
        Start-Sleep -Milliseconds 20
    } while ($true)
}
function Publish-ProtocolState([string]$directory, [string]$name, [string]$message, [switch]$Trace) {
    $path = Join-Path $directory $name
    $temporary = Join-Path $directory ('.message-' + [guid]::NewGuid().ToString('N'))
    # A real backup path avoids PowerShell converting a null string argument to ''.
    $backup = $temporary + '.backup'
    try {
        [IO.File]::WriteAllText($temporary, $message, [Text.UTF8Encoding]::new($false))
        $temporaryBytes = $null
        if ($Trace) {
            try { $temporaryBytes = (Get-Item -LiteralPath $temporary).Length }
            catch { $temporaryBytes = '<unavailable>' }
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(2)
        do {
            $lease = $null
            $phase = 'lease-open'
            try {
                $lease = [IO.FileStream]::new($path + ".lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                if ([IO.File]::Exists($path)) { $phase = 'replace'; [IO.File]::Replace($temporary, $path, $backup) }
                else { $phase = 'move'; [IO.File]::Move($temporary, $path) }
                return
            } catch [IO.IOException] {
                if ($Trace) { Write-ProtocolTrace 'publish' $phase 'io-exception' $path $lease $null $_ @{ Sequence = ($message -split ':', 2)[0]; TemporaryPath = $temporary; TemporaryExists = [IO.File]::Exists($temporary); TemporaryBytesAfterWrite = $temporaryBytes; BackupPath = $backup; BackupExists = [IO.File]::Exists($backup); WillRetry = ([DateTime]::UtcNow -lt $deadline) } }; if ([DateTime]::UtcNow -ge $deadline) { throw }
            } catch [UnauthorizedAccessException] {
                if ($Trace) { Write-ProtocolTrace 'publish' $phase 'access-exception' $path $lease $null $_ @{ Sequence = ($message -split ':', 2)[0]; TemporaryPath = $temporary; TemporaryExists = [IO.File]::Exists($temporary); TemporaryBytesAfterWrite = $temporaryBytes; BackupPath = $backup; BackupExists = [IO.File]::Exists($backup); WillRetry = ([DateTime]::UtcNow -lt $deadline) } }; if ([DateTime]::UtcNow -ge $deadline) { throw }
            } finally { if ($lease) { $lease.Dispose() } }
            Start-Sleep -Milliseconds 20
        } while ($true)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        if ([IO.File]::Exists($backup)) { [IO.File]::Delete($backup) }
    }
}
