using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace InstalledUpdates;

public sealed class DesktopUpdateService
{
    private readonly ReleaseClient _client;
    private readonly string _id;
    private readonly bool _memoria;
    private readonly Func<string, bool> _confirm;
    private readonly Action<string> _notice, _recommend;
    private readonly Func<Task> _shutdown, _prepareShutdown;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateManifest? _available;
    private DateTime _lastCheck = DateTime.MinValue;
    public DesktopUpdateService(string id, string repo, Func<string, bool> confirm, Action<string> notice,
        Action<string> recommend, Func<Task> shutdown, bool memoria = false, Func<Task>? prepareShutdown = null)
    {
        _prepareShutdown = prepareShutdown ?? (() => Task.CompletedTask);
        _id = id; _memoria = memoria; _confirm = confirm; _notice = notice; _recommend = recommend; _shutdown = shutdown;
        _client = new ReleaseClient(id, repo, Assembly.GetEntryAssembly()!.GetName().Version!.ToString(3));
    }
    public async Task CheckAsync(bool manual)
    {
        if (!await _gate.WaitAsync(0)) return;
        string? downloaded = null;
        bool helperStarted = false;
        try
        {
            CleanupExpiredPayloads();
            if (manual || DateTime.UtcNow - _lastCheck > TimeSpan.FromMinutes(15))
            {
                _available = await _client.CheckAsync(); _lastCheck = DateTime.UtcNow;
            }
            if (_available is null) { if (manual) _notice("최신 버전을 사용 중입니다."); return; }
            _recommend($"업데이트 {_available.Version} 설치…");
            if (!manual || !_confirm($"{_id} {_available.Version} 업데이트를 다운로드하고 앱을 다시 시작할까요?")) return;
            var binary = downloaded = await _client.DownloadAsync(_available);
            // Only our embedded helper is executable. The release supplies an EXE, never a script.
            var helper = Extract("InstalledUpdates.Apply-Update.ps1", Path.GetDirectoryName(binary)!);
            if (_memoria) helper = Extract("InstalledUpdates.Install-Memoria.ps1", Path.GetDirectoryName(binary)!);
            var target = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable.");
            var directory = Path.GetDirectoryName(binary)!;
            Extract("InstalledUpdates.StateProtocol.ps1", directory);
            var launcher = Extract("InstalledUpdates.Launch-Update.ps1", directory);
            var arguments = new[]
            { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", helper,
                "-PublishedBinary", binary, "-TargetPath", target, "-ExpectedSHA256", _available.Sha256,
                "-ExpectedSize", _available.Size.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-ExpectedVersion", _available.Version, "-ApplicationId", _id,
                "-ParentId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-SessionDirectory", directory };
            File.WriteAllText(Path.Combine(directory, "request.json"), System.Text.Json.JsonSerializer.Serialize(new { arguments, target }));
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", launcher, "-SessionDirectory", directory }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Original-user update companion did not start.");
            helperStarted = true;
            await UpdateHandshake.PrepareAndExitAsync(directory, _prepareShutdown, _shutdown);
        }
        catch (Exception ex) { if (manual) _notice("업데이트를 완료할 수 없습니다. " + ex.Message); }
        finally
        {
            if (downloaded is not null && !helperStarted)
            {
                try { Directory.Delete(Path.GetDirectoryName(downloaded)!, true); } catch { }
            }
            _gate.Release();
        }
    }
    private static void CleanupExpiredPayloads()
    {
        var root = Path.Combine(Path.GetTempPath(), "InstalledUpdates");
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
            try
            {
                if (Directory.GetCreationTimeUtc(directory) < DateTime.UtcNow.AddDays(-1)) Directory.Delete(directory, true);
            }
            catch { } // An active helper or antivirus may still hold a handle.
        }
    }
    private static string Extract(string resource, string directory)
    {
        using var stream = Assembly.GetEntryAssembly()!.GetManifestResourceStream(resource) ?? throw new InvalidOperationException("Missing update helper.");
        var path = Path.Combine(directory, resource.Replace("InstalledUpdates.", ""));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); stream.CopyTo(output); return path;
    }
}
