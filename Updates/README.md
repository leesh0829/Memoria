# Windows updates

Application ID: `Memoria`. Feed: `https://api.github.com/repos/leesh0829/Memoria/releases/latest`. Stable `vX.Y.Z` tags must match the project version. Release workflow publishes self-contained `Memoria.exe` and `update-windows.json` containing applicationId, version, assetUrl, sha256, size, releaseUrl and format=exe. Only strictly newer numeric versions are accepted.

Startup checks asynchronously; the existing context/tray menu changes to an update action without interrupting the app. Manual checking asks before downloading. JSON is capped at 1 MiB, EXEs at 512 MiB; requests have 30-second/10-minute time budgets. URLs stay on the pinned repo, with only GitHub HTTPS asset CDN redirects allowed.

An original-token companion requests normal UAC consent for the embedded native helper, which verifies product/version/size/hash and Authenticode signer continuity, waits up to 120 seconds for controlled exit, replaces only the running EXE, and asks the retained original-token companion to restart. It retains a backup until the new process survives five seconds and restores it on startup failure. No settings, rules, passages or databases are replaced. Unsigned installations accept only unsigned payloads; signed installations require the same valid signer.

Memoria published updates invoke the embedded existing scripts/Install-Memoria.ps1, which delegates verified replacement; its source-build install mode remains available.

Portable validation: `dotnet run --project tests/UpdateContract/UpdateContract.csproj`. Native Windows CI publishes and verifies the Windows application. This WSL session does not execute WPF/WinForms or PowerShell. Workflow configuration is prepared, not proof of a completed native build or installation. Authenticode signing secrets are not configured here.

Review fix: an original-token companion now performs success/rollback restarts, never the elevated helper. The helper validates/stages before a bounded ready acknowledgement, then waits for commit and actual parent exit; save failure or timeout sends abort. Successful/rejected downloads are removed by the companion. Native alternate-admin UAC verification remains required before installation.
