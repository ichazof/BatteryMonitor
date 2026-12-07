using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BatteryMonitor;

internal sealed record AppRelease(Version Version, Uri Download, long Size, string Digest, bool Installed);

internal static class GitHubUpdates
{
    private const int MetadataLimit = 256 * 1024;
    internal const long PackageLimit = 150L * 1024 * 1024;
    private const string Repository = "https://github.com/ichazof/BatteryMonitor";
    private static readonly Uri Latest = new("https://api.github.com/repos/ichazof/BatteryMonitor/releases/latest");
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { UserAgent = { new("BatteryMonitor", "1.0") } }
    };

    internal static Version CurrentVersion { get; } = Normalize(Assembly.GetExecutingAssembly().GetName().Version!);
    internal static string PackageName(bool installed) => installed ? "BatteryMonitor-x64.msi" : "BatteryMonitor-portable-x64.zip";

    public static async Task<AppRelease?> CheckAsync(bool installed, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        var buffer = new byte[MetadataLimit + 1];
        int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, deadline.Token)
            .ConfigureAwait(false);
        if (length > MetadataLimit) throw new InvalidDataException("Слишком большой ответ GitHub.");
        return ParseRelease(buffer.AsMemory(0, length), installed, CurrentVersion);
    }

    internal static AppRelease? ParseRelease(ReadOnlyMemory<byte> data, bool installed, Version current)
    {
        using var document = JsonDocument.Parse(data);
        var release = document.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) return null;

        string? tag = release.GetProperty("tag_name").GetString();
        if (tag is null || tag.Length < 2 || tag[0] != 'v' ||
            !Version.TryParse(tag[1..], out var version) || version.Build < 0 ||
            version.Revision >= 0 || tag != $"v{version}")
            throw new InvalidDataException("Номер релиза на GitHub выглядит некорректно.");
        if (version <= current) return null;

        string filename = PackageName(installed);
        Uri expected = new($"{Repository}/releases/download/{tag}/{filename}");
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != filename) continue;
            if (asset.GetProperty("state").GetString() != "uploaded" ||
                asset.GetProperty("browser_download_url").GetString() != expected.AbsoluteUri ||
                !asset.GetProperty("size").TryGetInt64(out long size) || size is <= 0 or > PackageLimit ||
                !asset.TryGetProperty("digest", out var checksum) || checksum.GetString() is not { } digest ||
                !ValidDigest(digest))
                break;
            return new(version, expected, size, digest, installed);
        }

        throw new InvalidDataException($"В релизе {tag} нет проверяемого файла {filename}.");
    }

    public static async Task DownloadAsync(AppRelease release, string destination, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        Uri uri = release.Download;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location)
                    throw new HttpRequestException("GitHub вернул перенаправление без адреса.");
                uri = new(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or
                        "github-releases.githubusercontent.com"))
                    throw new HttpRequestException("GitHub вернул неподдерживаемый адрес файла.");
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw InvalidPackage();
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                total += count;
                if (total > release.Size) throw InvalidPackage();
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            }

            if (total != release.Size || !MatchesDigest(hash.GetHashAndReset(), release.Digest)) throw InvalidPackage();
            return;
        }

        throw new HttpRequestException("Слишком много перенаправлений от GitHub.");
    }

    internal static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build));

    internal static bool ValidDigest(string digest) =>
        digest.Length == 71 && digest.StartsWith("sha256:", StringComparison.Ordinal) && digest[7..].All(Uri.IsHexDigit);

    internal static bool MatchesDigest(byte[] bytes, string digest) =>
        string.Equals("sha256:" + Convert.ToHexString(bytes), digest, StringComparison.OrdinalIgnoreCase);

    internal static InvalidDataException InvalidPackage() =>
        new("Размер или контрольная сумма файла обновления не совпали с данными GitHub.");
}
