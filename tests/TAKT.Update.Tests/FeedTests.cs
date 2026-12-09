using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace TAKT.Update.Tests;

public sealed class FeedTests
{
    private const string Asset = "https://github.com/DSuzuki35/takt/releases/download/v1.0.3/TAKT-1.0.3.zip";
    private static readonly Version Installed = new(1, 0, 2);
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private static string Feed(string? digest, bool draft = false, bool prerelease = false, string url = Asset) =>
        JsonSerializer.Serialize(new { tag_name = "v1.0.3", draft, prerelease, assets = new[] {
            new { name = "TAKT-1.0.3.zip", browser_download_url = url, size = 1, digest }
        } });

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("sha1:abad", false, false)]
    [InlineData("sha256:abcd", false, false)]
    public async Task RefusesUnsignedDigestMetadata(string? digest, bool draft, bool prerelease)
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Feed(digest, draft, prerelease)) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ReleaseFeed(client).LatestAsync(Installed, default));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IgnoresIneligibleRelease(bool draft, bool prerelease)
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(Feed(null, draft, prerelease)) }));
        Assert.Null(await new ReleaseFeed(client).LatestAsync(Installed, default));
    }

    [Fact]
    public async Task RateLimitAndCancellationRemainObservable()
    {
        using var client = new HttpClient(new Handler(_ => new(HttpStatusCode.Forbidden)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new ReleaseFeed(client).LatestAsync(Installed, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ReleaseFeed(client).LatestAsync(Installed, new(true)));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/download")]
    [InlineData("https://github.com.example.com/download")]
    [InlineData("https://evil@github.com/download")]
    public async Task DoesNotFollowUntrustedRedirects(string redirect)
    {
        int count = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            count++;
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(redirect);
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ReleaseFeed(client).DownloadAsync(
            new(new(1,0,3), new Uri(Asset), new string('0',64), 1), "unused", default));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task DirectOrRedirectedAssetMustMatchGitHubDigest()
    {
        byte[] content = [42];
        string digest = Convert.ToHexString(SHA256.HashData(content));
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                return new(HttpStatusCode.OK) { Content = new StringContent(Feed("sha256:" + digest)) };
            }

            if (request.RequestUri.Host == "github.com")
            {
                return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/id/content") } };
            }

            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        }));
        var feed = new ReleaseFeed(client);
        var release = await feed.LatestAsync(Installed, default);
        Assert.NotNull(release);
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await feed.DownloadAsync(release, file, default);
            Assert.Equal(content, File.ReadAllBytes(file));
            File.Delete(file);
            await Assert.ThrowsAsync<InvalidDataException>(() => feed.DownloadAsync(release with { Sha256 = new string('0',64) }, file, default));
        }
        finally { File.Delete(file); }
    }
}
