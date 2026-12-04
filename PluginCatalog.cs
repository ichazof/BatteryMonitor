using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BatteryMonitor;

internal sealed record CatalogEntry(string Id, string Name, string Description, string File, bool Included);
internal sealed record PluginCatalogSnapshot(CatalogEntry[] Entries, bool Online);
internal sealed record PluginCatalogFile(int SchemaVersion, CatalogEntry[] Plugins);

internal static partial class PluginCatalog
{
    private const string RepositoryPath = "/ichazof/BatteryMonitor/device-plugins/plugins/";
    private const string ResourcePrefix = "BatteryMonitor.Catalog.";
    private static readonly Uri BaseUri = new("https://raw.githubusercontent.com" + RepositoryPath);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 5 };

    public static bool IsManifestUri(Uri source) =>
        source.Scheme == "https" && source.IsDefaultPort && source.Host == BaseUri.Host &&
        source.UserInfo.Length == 0 && source.Query.Length == 0 && source.Fragment.Length == 0 &&
        source.AbsolutePath.StartsWith(RepositoryPath, StringComparison.Ordinal) &&
        IsManifestFile(source.AbsolutePath[RepositoryPath.Length..]);

    public static PluginCatalogSnapshot BuiltIn() => new(Parse(Embedded("catalog.json")), false);

    public static async Task<PluginCatalogSnapshot> FetchAsync(CancellationToken cancellation)
    {
        try
        {
            var bytes = await DevicePluginStore.DownloadContentAsync(new(BaseUri, "catalog.json"), cancellation)
                .ConfigureAwait(false);
            return new(Parse(bytes), true);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return BuiltIn(); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or IOException)
        {
            return BuiltIn();
        }
    }

    public static async Task<InstalledPlugin> GetPluginAsync(CatalogEntry entry, bool online, CancellationToken cancellation)
    {
        if (!IsManifestFile(entry.File)) throw new FormatException("Некорректное имя файла плагина.");
        var uri = new Uri(BaseUri, entry.File);
        var plugin = online || !entry.Included
            ? await DevicePluginStore.DownloadAsync(uri.AbsoluteUri, cancellation).ConfigureAwait(false)
            : new InstalledPlugin(uri.AbsoluteUri, DevicePluginStore.ParseManifest(Embedded(entry.File)));
        if (!string.Equals(plugin.Manifest.Id, entry.Id, StringComparison.Ordinal))
            throw new FormatException("ID загруженного плагина отличается от записи каталога.");
        return plugin;
    }

    private static CatalogEntry[] Parse(byte[] bytes)
    {
        var file = JsonSerializer.Deserialize<PluginCatalogFile>(bytes, Json);
        if (file is not { SchemaVersion: 1, Plugins.Length: <= 64 })
            throw new FormatException("Неподдерживаемая версия каталога.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in file.Plugins)
        {
            if (plugin is not { Id: { } id, Name: { Length: > 0 and <= 72 } name,
                    Description: { Length: > 0 and <= 250 } description, File: { } path } ||
                !DevicePluginStore.IsPluginId(id) || !IsManifestFile(path) || !ids.Add(id) ||
                string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(description) || description.Any(char.IsControl))
                throw new FormatException("Некорректная запись каталога.");
        }
        return file.Plugins;
    }

    private static byte[] Embedded(string name)
    {
        using var resource = typeof(PluginCatalog).Assembly.GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new IOException("Файл отсутствует во встроенном каталоге.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static bool IsManifestFile(string file) =>
        file != "catalog.json" && ManifestFile().IsMatch(file);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_.-]{0,62}\.json$")]
    private static partial Regex ManifestFile();
}
