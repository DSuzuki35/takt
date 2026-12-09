using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TAKT.Update;

public sealed record Release(Version Version, Uri Asset, string Sha256, long Size)
{
    public Uri Notes => new($"https://github.com/DSuzuki35/takt/releases/tag/v{Version}");
}

public sealed class ReleaseFeed
{
    private static readonly Uri Latest = new("https://api.github.com/repos/DSuzuki35/takt/releases/latest");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    public const long MaxArchive = 64L * 1024 * 1024;
    private readonly HttpClient client;
    public ReleaseFeed() : this(Client) { }
    internal ReleaseFeed(HttpClient client) => this.client = client;

    public static Version? NewerVersion(string? tag, Version installed)
    {
        if (tag == null || !tag.StartsWith('v') || !Version.TryParse(tag.AsSpan(1), out var version)
            || version.Build < 0 || version.Revision >= 0 || tag != "v" + version || version <= installed)
        {
            return null;
        }

        return version;
    }

    public async Task<Release?> LatestAsync(Version installed, CancellationToken token)
    {
        using var request = Request(Latest);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var body = new MemoryStream();
        await CopyLimitedAsync(response.Content, body, 1024 * 1024, token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body.ToArray());
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
        {
            return null;
        }

        Version? version = NewerVersion(root.GetProperty("tag_name").GetString(), installed);
        if (version == null)
        {
            return null;
        }

        string name = $"TAKT-{version}.zip";
        var assets = root.GetProperty("assets").EnumerateArray().Where(a => a.GetProperty("name").GetString() == name).ToArray();
        if (assets.Length != 1)
        {
            throw new InvalidDataException("Release must contain one " + name);
        }

        var asset = assets[0];
        string? digest = asset.GetProperty("digest").GetString();
        long size = asset.GetProperty("size").GetInt64();
        var url = new Uri($"https://github.com/DSuzuki35/takt/releases/download/v{version}/{name}");
        if (asset.GetProperty("browser_download_url").GetString() != url.AbsoluteUri || size is <= 0 or > MaxArchive
            || digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal) || !PackageLayout.IsHash(digest[7..]))
        {
            throw new InvalidDataException("The release asset URL, size or SHA-256 digest is invalid.");
        }

        return new(version, url, digest[7..], size);
    }

    public async Task DownloadAsync(Release release, string destination, CancellationToken token)
    {
        var url = release.Asset;
        for (int hop = 0; hop <= 5; hop++)
        {
            ValidateHost(url);
            using var request = Request(url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                url = new Uri(url, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await CopyLimitedAsync(response.Content, file, release.Size, token).ConfigureAwait(false);
            PackageLayout.CheckDigest(file, release);
            return;
        }
        throw new InvalidDataException("Too many release download redirects.");
    }

    private static void ValidateHost(Uri url)
    {
        if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0
            || url.IdnHost is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
        {
            throw new InvalidDataException("Refusing an unrecognized release download host.");
        }
    }

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TAKT-Updater", "1"));
        return request;
    }

    private static async Task CopyLimitedAsync(HttpContent content, Stream output, long limit, CancellationToken token)
    {
        if (content.Headers.ContentLength > limit)
        {
            throw new InvalidDataException("Response exceeds the size limit.");
        }

        using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[81920];
        int read;
        long total = 0;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("Response exceeds the size limit.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
    }
}
