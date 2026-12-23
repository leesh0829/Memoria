using System;
using System.IO;
using System.Text;
using System.Threading;
namespace InstalledUpdates;

// Every visible file is an immutable complete message. Open readers permit rename;
// publishers retry bounded sharing/rename races, never truncate a published file.
// A shared per-message lease also serializes Windows replacement namespace changes
// against opens: delete sharing alone does not guarantee a stable path snapshot.
internal static class StateProtocol
{
    internal static void Publish(string directory, string name, string message)
    {
        var path = Path.Combine(directory, name);
        var temporary = Path.Combine(directory, ".message-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(temporary, message, new UTF8Encoding(false));
            Retry(() => { using var lease = Lease(path); if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path); return true; });
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    internal static string Read(string directory, string name)
        => Retry(() =>
        {
            using var lease = Lease(Path.Combine(directory, name));
            try
            {
                using var stream = new FileStream(Path.Combine(directory, name), FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 65536) throw new InvalidDataException("Protocol message too large.");
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return reader.ReadToEnd().Trim();
            }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
        });
    private static FileStream Lease(string path)
        => new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static T Retry<T>(Func<T> action)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (true)
        {
            try { return action(); }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(20); }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline) { Thread.Sleep(20); }
        }
    }
}
