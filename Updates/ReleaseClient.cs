using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace InstalledUpdates;

public sealed record UpdateManifest(
    [property: JsonPropertyName("applicationId")] string ApplicationId,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("assetUrl")] string AssetUrl,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("releaseUrl")] string ReleaseUrl,
    [property: JsonPropertyName("format")] string Format);

// This file is deliberately identical in the four independent repositories.
public sealed class ReleaseClient
{
    public const int JsonLimit = 1024 * 1024;
    public const long ArtifactLimit = 512L * 1024 * 1024;
    private readonly string _applicationId, _repository;
    private readonly Version _current;
    private readonly HttpClient _http;
    public ReleaseClient(string applicationId, string repository, string current)
        : this(applicationId, repository, current, null) { }
    internal ReleaseClient(string applicationId, string repository, string current, HttpMessageHandler? handler)
    {
        _http = handler is null ? SharedHttp : new HttpClient(handler);
        _applicationId = applicationId; _repository = repository; _current = StableVersion(current);
    }
    private static readonly HttpClient SharedHttp = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("InstalledUpdates/1.0");
        return client;
    }
    private static Version StableVersion(string value)
    {
        if (value is null || !Regex.IsMatch(value, @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant)
            || !Version.TryParse(value, out var version)) throw new InvalidDataException("A stable numeric version is required.");
        return version;
    }
    private bool Pinned(string value, string suffix)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == "github.com"
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && uri.AbsolutePath == $"/{_repository}/{suffix}";
    }
    public void Validate(UpdateManifest m)
    {
        if (m is null || m.ApplicationId != _applicationId || StableVersion(m.Version) <= _current
            || m.Format != "exe" || m.Size <= 0 || m.Size > ArtifactLimit
            || m.Sha256 is null || !Regex.IsMatch(m.Sha256, "^[0-9a-fA-F]{64}$")) throw new InvalidDataException("Invalid update identity, version, size or digest.");
        if (!Pinned(m.ReleaseUrl, $"releases/tag/v{m.Version}")) throw new InvalidDataException("Foreign release.");
        if (!Uri.TryCreate(m.AssetUrl, UriKind.Absolute, out var asset) || !asset.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !Pinned(m.AssetUrl, $"releases/download/v{m.Version}/{Path.GetFileName(asset.AbsolutePath)}")) throw new InvalidDataException("Foreign artifact.");
    }
    public static UpdateManifest ParseManifest(byte[] bytes)
    {
        if (bytes.Length > JsonLimit) throw new InvalidDataException("Manifest too large.");
        try
        {
            var m = JsonSerializer.Deserialize<UpdateManifest>(bytes);
            if (m is null || m.ApplicationId is null || m.Version is null || m.AssetUrl is null || m.Sha256 is null || m.ReleaseUrl is null || m.Format is null) throw new InvalidDataException("Incomplete manifest.");
            return m;
        }
        catch (JsonException ex) { throw new InvalidDataException("Malformed manifest.", ex); }
    }
    public async Task<UpdateManifest?> CheckAsync(CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var bytes = await FetchBytes(new Uri($"https://api.github.com/repos/{_repository}/releases/latest"), JsonLimit, timeout.Token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(bytes); var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith("v", StringComparison.Ordinal) || StableVersion(tag[1..]) <= _current) return null;
        var metadata = release.GetProperty("assets").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "update-windows.json");
        var url = metadata.GetProperty("browser_download_url").GetString()!;
        if (!Pinned(url, $"releases/download/{tag}/update-windows.json")) throw new InvalidDataException("Foreign metadata.");
        var m = ParseManifest(await FetchBytes(new Uri(url), JsonLimit, timeout.Token).ConfigureAwait(false));
        Validate(m);
        if (tag != "v" + m.Version || release.GetProperty("html_url").GetString() != m.ReleaseUrl) throw new InvalidDataException("Release version mismatch.");
        return m;
    }
    public async Task<string> DownloadAsync(UpdateManifest m, CancellationToken token = default)
    {
        Validate(m);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var directory = Path.Combine(Path.GetTempPath(), "InstalledUpdates", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, _applicationId + ".exe");
        try
        {
            using var response = await Open(new Uri(m.AssetUrl), timeout.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is long size && size != m.Size) throw new InvalidDataException("Artifact size mismatch.");
            await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920]; long total = 0; int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
                {
                    total += read; if (total > m.Size) throw new InvalidDataException("Artifact exceeds declared size.");
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                }
                if (total != m.Size) throw new InvalidDataException("Truncated artifact.");
            }
            using var stream = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, timeout.Token).ConfigureAwait(false));
            if (!hash.Equals(m.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Artifact digest mismatch.");
            return file;
        }
        catch { Directory.Delete(directory, true); throw; }
    }
    public static void Verify(byte[] bytes, UpdateManifest m)
    {
        if (bytes.LongLength != m.Size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(m.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Artifact size/digest mismatch.");
    }
    private async Task<byte[]> FetchBytes(Uri uri, int cap, CancellationToken token)
    {
        using var response = await Open(uri, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > cap) throw new InvalidDataException("JSON too large.");
        using var result = new MemoryStream(); await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        { if (result.Length + count > cap) throw new InvalidDataException("JSON too large."); await result.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false); }
        return result.ToArray();
    }
    private async Task<HttpResponseMessage> Open(Uri uri, CancellationToken token)
    {
        for (var redirects = 0; redirects < 5; redirects++)
        {
            var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                var location = response.Headers.Location; response.Dispose();
                if (location is null) throw new InvalidDataException("Missing redirect.");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                    || !(uri.Host == "github.com" || uri.Host == "release-assets.githubusercontent.com" || uri.Host == "objects.githubusercontent.com")) throw new InvalidDataException("Untrusted redirect.");
                continue;
            }
            try { response.EnsureSuccessStatusCode(); return response; } catch { response.Dispose(); throw; }
        }
        throw new InvalidDataException("Too many redirects.");
    }
}
