using InstalledUpdates;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

var client = new ReleaseClient("Example", "leesh0829/Example", "1.2.3");
var body = Encoding.UTF8.GetBytes("verified binary");
var manifest = new UpdateManifest("Example", "1.2.4", "https://github.com/leesh0829/Example/releases/download/v1.2.4/Example.exe", Convert.ToHexString(SHA256.HashData(body)), body.Length, "https://github.com/leesh0829/Example/releases/tag/v1.2.4", "exe");
int passed = 0;
void Reject(Action test) { try { test(); } catch (InvalidDataException) { passed++; return; } throw new Exception("Invalid update accepted"); }
client.Validate(manifest); passed++;
foreach (var v in new[] { "1.2.3", "1.2.2", "1.2.4-beta", "v1.2.4", "1.2", "01.2.4", "1.2.4.1", "999999999999999.2.4" }) Reject(() => client.Validate(manifest with { Version = v }));
Reject(() => client.Validate(manifest with { ApplicationId = "Foreign" }));
Reject(() => client.Validate(manifest with { Size = 0 }));
Reject(() => client.Validate(manifest with { Size = ReleaseClient.ArtifactLimit + 1 }));
Reject(() => client.Validate(manifest with { Sha256 = "broken" }));
Reject(() => client.Validate(manifest with { Format = "zip" }));
foreach (var url in new[] { "http://github.com/leesh0829/Example/releases/download/v1.2.4/Example.exe", "https://evil.test/Example.exe", "https://github.com/leesh0829/Foreign/releases/download/v1.2.4/Example.exe", "https://github.com/leesh0829/Example/releases/download/v1.2.4/Example.exe?x=1", "https://github.com/leesh0829/Example/releases/download/v1.2.5/Example.exe" }) Reject(() => client.Validate(manifest with { AssetUrl = url }));
Reject(() => client.Validate(manifest with { ReleaseUrl = "https://github.com/foreign/Example/releases/tag/v1.2.4" }));
ReleaseClient.Verify(body, manifest); passed++;
Reject(() => ReleaseClient.Verify(Encoding.UTF8.GetBytes("corrupt binary!"), manifest));
Reject(() => ReleaseClient.Verify(body[..^1], manifest));
Reject(() => ReleaseClient.ParseManifest(new byte[ReleaseClient.JsonLimit + 1]));
Reject(() => ReleaseClient.ParseManifest(Encoding.UTF8.GetBytes("{}")));
Reject(() => ReleaseClient.ParseManifest(Encoding.UTF8.GetBytes("bad json")));
async Task RejectAsync(Func<Task> test)
{
    try { await test(); } catch (InvalidDataException) { passed++; return; }
    throw new Exception("Invalid HTTP update accepted");
}
string manifestUrl = "https://github.com/leesh0829/Example/releases/download/v1.2.4/update-windows.json";
string releaseJson = JsonSerializer.Serialize(new { draft = false, prerelease = false, tag_name = "v1.2.4", html_url = manifest.ReleaseUrl, assets = new[] { new { name = "update-windows.json", browser_download_url = manifestUrl } } });
byte[] manifestJson = JsonSerializer.SerializeToUtf8Bytes(manifest);
Func<HttpRequestMessage, HttpResponseMessage> route = request => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(request.RequestUri!.Host == "api.github.com" ? Encoding.UTF8.GetBytes(releaseJson) : request.RequestUri.ToString() == manifestUrl ? manifestJson : body) };
var network = new ReleaseClient("Example", "leesh0829/Example", "1.2.3", new FakeHttp(request => route(request)));
if ((await network.CheckAsync())?.Version != "1.2.4") throw new Exception("Stable release not detected"); passed++;
var downloaded = await network.DownloadAsync(manifest); if (!File.ReadAllBytes(downloaded).SequenceEqual(body)) throw new Exception("Download changed"); Directory.Delete(Path.GetDirectoryName(downloaded)!, true); passed++;
releaseJson = releaseJson.Replace("\"prerelease\":false", "\"prerelease\":true");
if (await network.CheckAsync() is not null) throw new Exception("Prerelease accepted"); passed++;
releaseJson = releaseJson.Replace("\"prerelease\":true", "\"prerelease\":false").Replace("\"draft\":false", "\"draft\":true");
if (await network.CheckAsync() is not null) throw new Exception("Draft accepted"); passed++;
route = _ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[ReleaseClient.JsonLimit + 1]) };
await RejectAsync(async () => { await network.CheckAsync(); });
route = _ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("corrupt binary!")) };
await RejectAsync(async () => { await network.DownloadAsync(manifest); });
route = _ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body[..^1]) };
await RejectAsync(async () => { await network.DownloadAsync(manifest); });
route = _ => new(System.Net.HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://evil.test/payload.exe") } };
await RejectAsync(async () => { await network.DownloadAsync(manifest); });
route = _ => new(System.Net.HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://evil.test/payload.exe") } };
await RejectAsync(async () => { await network.DownloadAsync(manifest); });
var session = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
try
{
    bool prepared = false, exited = false;
    Func<Task> prepare = () => { prepared = true; return Task.CompletedTask; };
    Func<Task> exit = () => { exited = true; return Task.CompletedTask; };
    File.WriteAllText(Path.Combine(session, "helper.state"), "failed:signature rejected");
    try { await UpdateHandshake.PrepareAndExitAsync(session, prepare, exit); throw new Exception("Rejected preflight exited"); } catch (InvalidOperationException) { }
    if (prepared || exited || File.ReadAllText(Path.Combine(session,"app.state")) != "abort") throw new Exception("Preflight must preserve parent"); passed++;
    File.WriteAllText(Path.Combine(session, "helper.state"), "ready");
    try { await UpdateHandshake.PrepareAndExitAsync(session, () => throw new IOException("save failed"), exit); throw new Exception("Save failure accepted"); } catch (IOException) { }
    if (exited || File.ReadAllText(Path.Combine(session,"app.state")) != "abort") throw new Exception("Save failure must abort"); passed++;
    await UpdateHandshake.PrepareAndExitAsync(session, prepare, exit);
    if (!prepared || !exited || File.ReadAllText(Path.Combine(session,"app.state")) != "commit") throw new Exception("Ready/save/commit/exit order broken"); passed++;
    try { await UpdateHandshake.PrepareAndExitAsync(session, prepare, () => throw new IOException("exit failed")); throw new Exception("Exit failure accepted"); } catch (IOException) { }
    if (File.ReadAllText(Path.Combine(session,"app.state")) != "abort") throw new Exception("Exit failure must revoke commit"); passed++;
    File.Delete(Path.Combine(session,"helper.state")); exited = false;
    try { await UpdateHandshake.PrepareAndExitAsync(session, prepare, exit, TimeSpan.FromMilliseconds(1)); throw new Exception("Missing helper accepted"); } catch (TimeoutException) { }
    if (exited || File.ReadAllText(Path.Combine(session,"app.state")) != "abort") throw new Exception("Timeout must preserve parent"); passed++;
}
finally { Directory.Delete(session, true); }

var atomicDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")); Directory.CreateDirectory(atomicDirectory);
try
{
    string Message(int index) => index + ":" + new string('한', 8192);
    StateProtocol.Publish(atomicDirectory, "test.state", Message(0));
    if (StateProtocol.Read(atomicDirectory, "test.state") != Message(0)) throw new Exception("Complete UTF8 publication failed"); passed++;
    // Acceptance follows the caller's 100 ms polling cadence. This deliberately
    // replaces the stronger unpaced-progress stress; it does not promise fairness.
    using var stopPolling = new CancellationTokenSource();
    TaskCompletionSource<bool> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    var startPolling = Gate();
    var readerReady = Enumerable.Range(0, 3).Select(_ => Gate()).ToArray();
    var firstFrameSeen = Enumerable.Range(0, 3).Select(_ => Gate()).ToArray();
    var validated = new int[3]; var intermediate = new int[3]; var burstSamples = new int[3];
    int published = 0, writerActive = 0;
    var writer = Task.Run(async () =>
    {
        try
        {
            await startPolling.Task.WaitAsync(TimeSpan.FromSeconds(10), stopPolling.Token);
            Volatile.Write(ref writerActive, 1);
            StateProtocol.Publish(atomicDirectory, "test.state", Message(1));
            Interlocked.Increment(ref published);
            // Every reader must validate frame 1 before the remaining 199 writes.
            await Task.WhenAll(firstFrameSeen.Select(g => g.Task)).WaitAsync(TimeSpan.FromSeconds(10), stopPolling.Token);
            for (int index = 2; index <= 200; index++)
            {
                stopPolling.Token.ThrowIfCancellationRequested();
                StateProtocol.Publish(atomicDirectory, "test.state", Message(index));
                Interlocked.Increment(ref published);
            }
        }
        catch { stopPolling.Cancel(); throw; }
        finally { Volatile.Write(ref writerActive, 0); }
    });
    var readers = Enumerable.Range(0, 3).Select(reader => Task.Run(async () =>
    {
        try
        {
            readerReady[reader].SetResult(true);
            await startPolling.Task.WaitAsync(TimeSpan.FromSeconds(10), stopPolling.Token);
            do
            {
                stopPolling.Token.ThrowIfCancellationRequested();
                var value = StateProtocol.Read(atomicDirectory, "test.state");
                var separator = value.IndexOf(':');
                if (separator < 1 || !int.TryParse(value[..separator], out var index) || value != Message(index)) throw new Exception($"Partial state read: chars={value.Length}, prefix={value[..Math.Min(value.Length, 40)]}");
                Interlocked.Increment(ref validated[reader]);
                if (index > 0 && index < 200 && Volatile.Read(ref writerActive) != 0)
                {
                    Interlocked.Increment(ref intermediate[reader]);
                    if (index > 1) Interlocked.Increment(ref burstSamples[reader]);
                }
                if (index == 1) firstFrameSeen[reader].TrySetResult(true);
                await Task.Delay(100, stopPolling.Token);
            } while (!writer.IsCompleted);
        }
        catch { stopPolling.Cancel(); throw; }
    })).ToArray();
    var concurrent = readers.Append(writer).ToArray();
    try
    {
        await Task.WhenAll(readerReady.Select(g => g.Task)).WaitAsync(TimeSpan.FromSeconds(10), stopPolling.Token);
        startPolling.SetResult(true);
        await Task.WhenAll(concurrent);
        if (published != 200 || intermediate.Any(count => count < 1) || validated.Any(count => count < 1)) throw new Exception("Coordinated intermediate publication coverage missing");
        passed++;
    }
    finally
    {
        stopPolling.Cancel();
        startPolling.TrySetCanceled(stopPolling.Token);
        // Observe/stop every fixture task before directory cleanup; primary errors
        // already propagate from the guarded awaits above, never count as samples.
        try { await Task.WhenAll(concurrent); } catch { }
        Console.WriteLine($"State fixture cadence=100ms published={published}; validated=[{string.Join(',', validated)}]; intermediate=[{string.Join(',', intermediate)}]; burstSamples=[{string.Join(',', burstSamples)}]");
    }
    if (StateProtocol.Read(atomicDirectory, "test.state") != Message(200)) throw new Exception("Final completion lost after writer exit"); passed++;
    Task? pendingPublication = null;
    try
    {
        using (var exclusiveLease = new FileStream(Path.Combine(atomicDirectory, "test.state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pendingPublication = Task.Run(() => StateProtocol.Publish(atomicDirectory, "test.state", Message(201)));
            await Task.Delay(100);
            if (pendingPublication.IsCompleted) throw new Exception("Publication ignored an exclusive read/write lease");
        }
        await pendingPublication;
    }
    finally { if (pendingPublication is not null) await pendingPublication; }
    if (StateProtocol.Read(atomicDirectory, "test.state") != Message(201)) throw new Exception("Publication did not recover from a transient lease"); passed++;
    if (Directory.EnumerateFiles(atomicDirectory, ".message-*").Any()) throw new Exception("Publication temporary files leaked"); passed++;
}
finally { Directory.Delete(atomicDirectory, true); }

Console.WriteLine($"PASS: {passed} update contract, HTTP, handshake and atomic state checks");

sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(respond(request));
}
