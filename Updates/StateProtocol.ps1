# Files are complete immutable messages, published by same-directory atomic rename.
# Readers permit delete/rename; transient Windows sharing races get a bounded retry.
function Read-ProtocolState([string]$directory, [string]$name) {
    $path = Join-Path $directory $name
    $deadline = [DateTime]::UtcNow.AddSeconds(2)
    do {
        $stream = $null; $reader = $null; $lease = $null
        try {
            $lease = [IO.FileStream]::new($path + ".lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $stream = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            if ($stream.Length -gt 65536) { throw [IO.InvalidDataException]::new('Protocol message too large') }
            $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
            return $reader.ReadToEnd().Trim()
        } catch {
            # Classify the actual exception; native PS5.1 typed catches selected a
            # not-found body for a real lease sharing IOException in retained CI.
            $actual = $_.Exception
            while (($actual -is [Management.Automation.RuntimeException] -or $actual -is [Reflection.TargetInvocationException]) -and $actual.InnerException) { $actual = $actual.InnerException }
            if ($actual -is [IO.FileNotFoundException] -or $actual -is [IO.DirectoryNotFoundException]) { return '' }
            if ($actual -is [IO.InvalidDataException]) { throw }
            if ($actual -is [IO.IOException] -or $actual -is [UnauthorizedAccessException]) {
                if ([DateTime]::UtcNow -ge $deadline) { throw }
            } else { throw }
        } finally { if ($reader) { $reader.Dispose() }; if ($stream) { $stream.Dispose() }; if ($lease) { $lease.Dispose() } }
        Start-Sleep -Milliseconds 20
    } while ($true)
}
function Publish-ProtocolState([string]$directory, [string]$name, [string]$message) {
    $path = Join-Path $directory $name
    $temporary = Join-Path $directory ('.message-' + [guid]::NewGuid().ToString('N'))
    # A real backup path avoids PowerShell converting a null string argument to ''.
    $backup = $temporary + '.backup'
    try {
        [IO.File]::WriteAllText($temporary, $message, [Text.UTF8Encoding]::new($false))
        $deadline = [DateTime]::UtcNow.AddSeconds(2)
        do {
            $lease = $null
            try {
                $lease = [IO.FileStream]::new($path + ".lock", [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                if ([IO.File]::Exists($path)) { [IO.File]::Replace($temporary, $path, $backup) }
                else { [IO.File]::Move($temporary, $path) }
                return
            } catch [IO.IOException] { if ([DateTime]::UtcNow -ge $deadline) { throw }
            } catch [UnauthorizedAccessException] { if ([DateTime]::UtcNow -ge $deadline) { throw }
            } finally { if ($lease) { $lease.Dispose() } }
            Start-Sleep -Milliseconds 20
        } while ($true)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
        if ([IO.File]::Exists($backup)) { [IO.File]::Delete($backup) }
    }
}
