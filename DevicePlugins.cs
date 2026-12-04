using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HidSharp;

namespace BatteryMonitor;

internal sealed record BatteryValueFormat(int Offset, int Minimum, int Maximum, int? ChargingOffset, int? ChargingMask)
{
    public BatteryReading? Decode(ReadOnlySpan<byte> response)
    {
        if (Offset >= response.Length || response[Offset] < Minimum || response[Offset] > Maximum) return null;
        bool? charging = ChargingOffset is int index && index < response.Length && ChargingMask is int mask
            ? (response[index] & mask) != 0 : null;
        return new((100 * (response[Offset] - Minimum) + (Maximum - Minimum) / 2) / (Maximum - Minimum), charging);
    }
}

internal sealed record HidPluginProtocol(ushort VendorId, ushort ProductId, uint Usage, string Operation,
    string? Request, string ResponsePrefix)
{
    public BatteryReading? Read(HidDevice device, BatteryValueFormat format)
    {
        var descriptor = device.GetReportDescriptor();
        if (!descriptor.DeviceItems.Any(item => item.Usages.GetAllValues().Contains(Usage))) return null;
        byte[] prefix = Convert.FromHexString(ResponsePrefix);
        bool feature = Operation == "feature";
        var reports = feature ? descriptor.FeatureReports : descriptor.InputReports;
        int reportLength = reports.FirstOrDefault(report => report.ReportID == prefix[0])?.Length ?? 0;
        if (reportLength < prefix.Length || reportLength > 512 || format.Offset >= reportLength) return null;
        if (feature)
        {
            int length = device.GetMaxFeatureReportLength();
            if (length < reportLength || length > 512) return null;
            var bytes = new byte[length];
            bytes[0] = prefix[0];
            using var stream = HidReports.Open(device);
            stream.GetFeature(bytes);
            return Decode(bytes);
        }

        byte[] request = Convert.FromHexString(Request!);
        int output = device.GetMaxOutputReportLength();
        int input = device.GetMaxInputReportLength();
        if (output < request.Length || output > 512 || input < reportLength || input > 512 ||
            !descriptor.OutputReports.Any(report => report.ReportID == request[0] && report.Length >= request.Length))
            return null;
        using (var stream = HidReports.Open(device))
        {
            var report = new byte[output];
            request.CopyTo(report, 0);
            stream.Write(report);
            var response = HidReports.Read(stream, input, data => Decode(data) is not null, null);
            return response is null ? null : Decode(response);
        }

        BatteryReading? Decode(byte[] response)
        {
            if (response.Length < reportLength) return null;
            var data = response.AsSpan(0, reportLength);
            return data.StartsWith(prefix) ? format.Decode(data) : null;
        }
    }
}

internal sealed record GattPluginProtocol(string DeviceName, Guid Service, Guid Characteristic);

internal sealed record PluginManifest(int SchemaVersion, string Id, string Name, DeviceKind Kind,
    HidPluginProtocol? Hid, GattPluginProtocol? Gatt, BatteryValueFormat? Value, string? Provider);

internal sealed record InstalledPlugin(string Source, PluginManifest Manifest)
{
    public override string ToString() => $"{Manifest.Name} · {Manifest.Id}";
}

internal sealed partial class DevicePluginStore(string directory)
{
    private const int MaximumSize = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 8,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<DeviceKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false
    });

    public static DevicePluginStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryMonitor", "Plugins"));

    public InstalledPlugin[] List()
    {
        if (!Directory.Exists(directory)) return [];
        var result = new List<InstalledPlugin>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                using var input = File.OpenRead(file);
                if (input.Length > MaximumSize * 2) continue;
                var plugin = JsonSerializer.Deserialize<InstalledPlugin>(input, Json);
                if (plugin is null || !string.Equals(Path.GetFileNameWithoutExtension(file), plugin.Manifest?.Id, StringComparison.Ordinal))
                    continue;
                ValidateSource(plugin);
                result.Add(plugin);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException) { }
        }
        return result.ToArray();
    }

    public static async Task<InstalledPlugin> DownloadAsync(string link, CancellationToken cancellation)
    {
        if (!TryPluginUri(link, out var source))
            throw new FormatException("Нужна прямая HTTPS-ссылка на файл .json из GitHub Releases или каталога BatteryMonitor.");
        var data = await DownloadContentAsync(source!, cancellation).ConfigureAwait(false);
        var plugin = new InstalledPlugin(source!.AbsoluteUri, ParseManifest(data));
        ValidateSource(plugin);
        return plugin;
    }

    private static bool TryPluginUri(string? link, out Uri? uri) =>
        TryReleaseUri(link, out uri) || uri is not null && PluginCatalog.IsManifestUri(uri);

    internal static async Task<byte[]> DownloadContentAsync(Uri source, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        Uri uri = source;
        for (int redirect = 0; redirect < 4; redirect++)
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location)
                    throw new HttpRequestException("GitHub вернул перенаправление без адреса.");
                uri = new Uri(uri, location);
                if (!IsHttps(uri) || !(TryReleaseUri(uri.AbsoluteUri, out _) ||
                    uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or
                        "github-releases.githubusercontent.com"))
                    throw new HttpRequestException("GitHub перенаправил загрузку на неподдерживаемый адрес.");
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumSize) throw SizeError();
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var buffer = new byte[MaximumSize + 1];
            int length = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token)
                .ConfigureAwait(false);
            if (length > MaximumSize) throw SizeError();
            return buffer[..length];
        }
        throw new HttpRequestException("Слишком много перенаправлений от GitHub.");
    }

    internal static PluginManifest ParseManifest(ReadOnlySpan<byte> json)
    {
        if (json.Length > MaximumSize) throw SizeError();
        if (json.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) json = json[3..];
        var manifest = JsonSerializer.Deserialize<PluginManifest>(json, Json);
        Validate(manifest);
        return manifest!;
    }

    public void Install(InstalledPlugin plugin)
    {
        ValidateSource(plugin);
        Directory.CreateDirectory(directory);
        string file = FilePath(plugin.Manifest.Id);
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(plugin, Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Remove(InstalledPlugin plugin) => File.Delete(FilePath(plugin.Manifest.Id));

    private string FilePath(string id) => PluginId().IsMatch(id)
        ? Path.Combine(directory, id + ".json") : throw new FormatException("Некорректный ID плагина.");

    private static void ValidateSource(InstalledPlugin plugin)
    {
        Validate(plugin.Manifest);
        if (!TryPluginUri(plugin.Source, out var source) ||
            plugin.Manifest.Provider is not null && !PluginCatalog.IsManifestUri(source!))
            throw new FormatException("Некорректный источник плагина.");
    }

    internal static void Validate(PluginManifest? manifest)
    {
        if (manifest is not { SchemaVersion: 1, Id: { } id, Name: { Length: > 0 and <= 72 } name } ||
            !IsPluginId(id) || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            !Enum.IsDefined(manifest.Kind))
            throw new FormatException("Некорректный манифест плагина или неподдерживаемая версия.");

        if (manifest.Provider is { } provider)
        {
            if (!BatteryProviders.SupportsPlugin(id, provider) ||
                manifest.Hid is not null || manifest.Gatt is not null || manifest.Value is not null)
                throw new FormatException("Неизвестный встроенный протокол.");
            return;
        }

        if (id.StartsWith("battery-monitor.", StringComparison.Ordinal) ||
            (manifest.Hid is null) == (manifest.Gatt is null) || manifest.Value is not { } value ||
            value.Offset is < 0 or >= 512 || value.Minimum is < 0 or >= 255 ||
            value.Maximum <= value.Minimum || value.Maximum > 255 ||
            (value.ChargingOffset is null) != (value.ChargingMask is null) ||
            value.ChargingOffset is < 0 or >= 512 || value.ChargingMask is < 1 or > 255)
            throw new FormatException("Некорректное описание транспорта или формата заряда.");

        if (manifest.Hid is { } hid && (hid.VendorId == 0 || hid.ProductId == 0 ||
            (hid.Usage >> 16) < 0xFF00 || !IsHex(hid.ResponsePrefix) ||
            (hid.Operation switch
            {
                "feature" => hid.Request is not null,
                "exchange" => !IsHex(hid.Request) || hid.ResponsePrefix.Length < 4,
                _ => true
            })))
            throw new FormatException("Некорректное описание USB HID-запроса.");

        if (manifest.Gatt is { } gatt && (string.IsNullOrWhiteSpace(gatt.DeviceName) ||
            gatt.DeviceName.Length > 72 || gatt.DeviceName.Any(char.IsControl) ||
            gatt.Service == Guid.Empty || gatt.Characteristic == Guid.Empty))
            throw new FormatException("Некорректное описание Bluetooth LE GATT.");
    }

    internal static bool IsPluginId(string id) => PluginId().IsMatch(id);

    private static bool IsHex(string? value) => value is { Length: > 0 and <= 128 } &&
        value.Length % 2 == 0 && value.All(Uri.IsHexDigit);

    private static bool TryReleaseUri(string? link, out Uri? uri) =>
        Uri.TryCreate(link, UriKind.Absolute, out uri) && IsHttps(uri) && uri.Host == "github.com" &&
        GitHubAsset().IsMatch(uri.AbsolutePath) && uri.Query.Length == 0;

    private static bool IsHttps(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static FormatException SizeError() => new("Файл плагина превышает 16 КБ.");

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,62}\.[a-z0-9][a-z0-9_.-]{0,62}$")]
    private static partial Regex PluginId();

    [GeneratedRegex(@"^/[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+/releases/(?:latest/download/|download/[^/]+/)[a-zA-Z0-9_.-]+\.json$")]
    private static partial Regex GitHubAsset();
}
