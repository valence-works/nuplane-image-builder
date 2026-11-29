using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nuplane.ImageBuilder;

public sealed record ImageRecipe(
    int SchemaVersion,
    string BaseImage,
    string Shells,
    Dictionary<string, string> Packages,
    string? NuGetConfig = null,
    bool PullBaseImage = false,
    string? Platform = null);

public sealed record LockedPackage(string Id, string Version, string Sha512);

public sealed record ProfileLock(
    int SchemaVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseImageId,
    string Platform,
    string TargetFramework,
    string ShellSettingsSha256,
    JsonElement NuGetLock,
    IReadOnlyList<LockedPackage> Packages,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseImageDigest = null);

public sealed record BuildResult(string Image, string ImageId, string BaseImageId, string Platform,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaseImageDigest = null);
