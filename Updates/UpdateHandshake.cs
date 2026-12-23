using System;
using System.IO;
using System.Threading.Tasks;
namespace InstalledUpdates;

internal static class UpdateHandshake
{
    internal static async Task PrepareAndExitAsync(string directory, Func<Task> prepare, Func<Task> exit,
        TimeSpan? readyTimeout = null)
    {
        void Signal(string state) => File.WriteAllText(Path.Combine(directory, "app.state"), state);
        try
        {
            var deadline = DateTime.UtcNow + (readyTimeout ?? TimeSpan.FromSeconds(90));
            while (true)
            {
                var path = Path.Combine(directory, "helper.state");
                var state = File.Exists(path) ? File.ReadAllText(path).Trim() : "";
                if (state == "ready") break;
                if (state.StartsWith("failed:", StringComparison.Ordinal)) throw new InvalidOperationException(state);
                if (DateTime.UtcNow >= deadline) throw new TimeoutException("Installer preflight did not acknowledge readiness.");
                await Task.Delay(100);
            }
            await prepare().WaitAsync(TimeSpan.FromSeconds(60));
            Signal("commit");
            await exit();
        }
        catch { Signal("abort"); throw; }
    }
}
