using System.Text.Json;

namespace Nuplane.ImageBuilder;

public sealed record ImageRecipe(
    int SchemaVersion,
    string BaseImage,
    string Shells,
    Dictionary<string, string> Packages,
    string? NuGetConfig = null);

public sealed record LockedPackage(string Id, string Version, string Sha512);

public sealed record ProfileLock(
    int SchemaVersion,
    string BaseImageId,
    string Platform,
    string TargetFramework,
    string ShellSettingsSha256,
    JsonElement NuGetLock,
    IReadOnlyList<LockedPackage> Packages);

public sealed record BuildResult(string Image, string ImageId, string BaseImageId, string Platform);
