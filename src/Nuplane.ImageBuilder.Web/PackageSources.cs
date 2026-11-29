using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Nuplane.ImageBuilder.Web;

internal sealed record PackageEntry(string Id, string Version, string Source, string? Description = null,
    IReadOnlyList<string>? Dependencies = null);
internal sealed record PackageMatch(string Id, IReadOnlyList<string> Versions, string Source, string? Description);

internal sealed class PackageSources(HttpClient http)
{
    public const string PublicFeed = "https://api.nuget.org/v3/index.json";

    public async Task<IReadOnlyList<PackageMatch>> SearchAsync(string? feed, string? query, CancellationToken token)
    {
        var source = ValidateFeed(feed) ?? PublicFeed;
        var search = (query ?? "").Trim();
        if (search.Length > 100)
            throw new ArgumentException("Search with at most 100 characters.");
        if (Path.IsPathFullyQualified(source))
        {
            return Directory.EnumerateFiles(source, "*.nupkg", SearchOption.AllDirectories)
                .Select(file => TryRead(file, "custom"))
                .OfType<PackageEntry>()
                .Where(package => package.Id.Contains(search, StringComparison.OrdinalIgnoreCase))
                .GroupBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .Select(group => new PackageMatch(group.Key, group.Select(package => package.Version).Distinct().Reverse().ToArray(),
                    "custom", group.First().Description))
                .ToArray();
        }

        try
        {
            var index = await http.GetFromJsonAsync<JsonElement>(source, token);
            var resource = index.GetProperty("resources").EnumerateArray()
                .FirstOrDefault(row => row.TryGetProperty("@type", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.GetString()!.StartsWith("SearchQueryService", StringComparison.Ordinal));
            if (resource.ValueKind == JsonValueKind.Undefined)
                throw new InvalidOperationException("This feed does not advertise a search endpoint. Enter a package ID and version.");

            var endpoint = FeedUri(resource.GetProperty("@id").GetString()!);
            var url = new UriBuilder(endpoint);
            var parameters = "q=" + Uri.EscapeDataString(search) + "&take=12&prerelease=true&semVerLevel=2.0.0";
            url.Query = string.IsNullOrEmpty(endpoint.Query) ? parameters : endpoint.Query[1..] + "&" + parameters;
            var response = await http.GetFromJsonAsync<JsonElement>(url.Uri, token);
            var key = string.Equals(source, PublicFeed, StringComparison.OrdinalIgnoreCase) ? "nuget" : "custom";
            return response.GetProperty("data").EnumerateArray().Select(row =>
            {
                var current = row.GetProperty("version").GetString()!;
                var versions = row.TryGetProperty("versions", out var entries)
                    ? entries.EnumerateArray().Reverse().Select(entry => entry.GetProperty("version").GetString()!).Prepend(current)
                        .Distinct().Take(50).ToArray()
                    : [current];
                return new PackageMatch(row.GetProperty("id").GetString()!, versions, key,
                    row.TryGetProperty("description", out var description) ? description.GetString() : null);
            }).ToArray();
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException("Feed search failed. Check the NuGet v3 URL or add an exact package ID and version.", error);
        }
        catch (Exception error) when (error is KeyNotFoundException or JsonException)
        {
            throw new InvalidOperationException("The feed returned an invalid NuGet v3 search response.", error);
        }
    }

    public static string? ValidateFeed(string? value)
    {
        var feed = value?.Trim();
        if (string.IsNullOrEmpty(feed))
            return null;
        if (Path.IsPathFullyQualified(feed))
        {
            if (!Directory.Exists(feed))
                throw new ArgumentException("Choose a feed folder on the build machine.");
            return Path.GetFullPath(feed);
        }
        return FeedUri(feed).AbsoluteUri;
    }

    private static Uri FeedUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && (uri.Scheme != "http" || !uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Enter an HTTPS NuGet v3 index or a local feed folder. Use credential configuration for private feeds.");
        return uri;
    }

    public static PackageEntry Read(string archive, string source)
    {
        using var zip = ZipFile.OpenRead(archive);
        var manifest = zip.Entries.FirstOrDefault(entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
            && !entry.FullName.Contains('/') && !entry.FullName.Contains('\\'));
        if (manifest is null || manifest.Length > 512 * 1024)
            throw new InvalidDataException("The archive must contain a valid NuGet manifest.");
        using var reader = XmlReader.Create(manifest.Open(), new XmlReaderSettings
        {
            CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 512 * 1024
        });
        var root = XDocument.Load(reader).Root;
        var metadata = root?.Element(root.Name.Namespace + "metadata");
        string Value(string name) => metadata?.Element(metadata.Name.Namespace + name)?.Value.Trim() ?? "";
        var dependencies = metadata?.Element(metadata.Name.Namespace + "dependencies")?
            .Descendants(metadata.Name.Namespace + "dependency")
            .Where(dependency => dependency.Attribute("id") is not null)
            .Select(dependency => ((string?)dependency.Attribute("id"), (string?)dependency.Attribute("version")))
            .Select(dependency => string.Join(" ", new[] { dependency.Item1, dependency.Item2 }.OfType<string>()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new PackageEntry(Value("id"), Value("version"), source, Value("description"), dependencies);
        ValidatePackage(result);
        return result;
    }

    public static PackageEntry? TryRead(string archive, string source)
    {
        try
        {
            return Read(archive, source);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or XmlException)
        {
            return null;
        }
    }

    public static void ValidatePackage(PackageEntry entry)
    {
        if (entry.Id is null || entry.Version is null || !Regex.IsMatch(entry.Id, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z") ||
            entry.Version.Length > 100 || !Regex.IsMatch(entry.Version, @"\A[0-9]+(\.[0-9]+){1,3}(-[A-Za-z0-9.-]+)?\z"))
            throw new ArgumentException("Use a NuGet package ID and an exact version such as 1.2.3.");
    }
}
