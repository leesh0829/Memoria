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
Console.WriteLine($"PASS: {passed} update contract and HTTP checks");

sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(respond(request));
}
