# Nuplane Image Builder

Build a specialized container image from a NuGet package list and CShells settings. Use the `nuplane-image` CLI or call the same builder from C#. The included CShells Host is a .NET 10 ASP.NET Core base with Nuplane and CShells and zero application features.

## Install the .NET tool

Once the package is available on NuGet.org, install `Nuplane.ImageBuilder.Tool` with the .NET 10 SDK. Add `--prerelease` for the latest preview or `--version <version>` to pin a release.

```sh
dotnet tool install --global Nuplane.ImageBuilder.Tool
nuplane-image --version
nuplane-image --help
```

To pin the tool for a team, install it with `dotnet tool install --local Nuplane.ImageBuilder.Tool --version <version>` and commit the tool manifest. Developers can then run `dotnet tool restore` and invoke it with `dotnet tool run nuplane-image --help`. The [sample below](#try-the-sample) also shows how to pack and install the tool from source.

## Open the web workbench

Try the [hosted Hello walkthrough](https://lilac-walrus-qev9.here.now/) in your browser. It replays real Docker results for the same profile with the Hello feature enabled and disabled. It includes the manifest, cargo inspection, and a downloadable recipe for each setting.

From the checkout, run `dotnet run --project src/Nuplane.ImageBuilder.Web` and open `http://127.0.0.1:5187`. You need the .NET 10 SDK, Docker, and Buildx. Set `NUPLANE_WORKBENCH_PORT` to use a different loopback port.

Choose **Try the Hello example** to pack a sample package, review the plan, build and verify the image, then open the running endpoint. For your own profile, choose a base, search NuGet.org, connect a NuGet v3 feed or local feed folder, or upload `.nupkg` files. Edit CShells settings, review the resolved manifest, and inspect the baked cargo after the build. For authenticated feeds, enter an exact package ID and version and configure the local NuGet credentials for the `custom` source.

The workbench resolves recipes through the same C# library as the CLI. **Export recipe** downloads the recipe, lock, shell settings, source configuration, and any uploaded archives used as a local feed. Extract the ZIP and run `nuplane-image build recipe.json --tag my-profile:local`. Use a registry-backed base for a lock you want to build on another machine.

The workbench listens on loopback and uses the current user's Docker and NuGet configuration. Browser drafts and uploaded archives are retained locally. Build working files go under `.artifacts/workbench`.

To refresh the hosted recording, start the local workbench on port 5187 and run `python3 tools/export-hosted-preview.py`. The script builds and verifies both variants using the same package archive, captures their endpoint responses, and exports the static site to `.artifacts/hosted-preview/site`.

## Try the sample

You need the .NET 10 SDK and Docker with a Buildx builder that can see locally tagged Linux images.

```sh
docker buildx build --load -t cshells-host:local -f src/CShells.Host/Dockerfile .
dotnet pack examples/HelloFeature -o .artifacts/feed
dotnet pack src/Nuplane.ImageBuilder.Cli -o .artifacts/tools
dotnet tool install Nuplane.ImageBuilder.Tool --version 0.1.0-preview.2 \
  --tool-path .artifacts/bin --source .artifacts/tools

.artifacts/bin/nuplane-image plan examples/hello.json --lock .artifacts/hello.lock.json
.artifacts/bin/nuplane-image build examples/hello.json --lock .artifacts/hello.lock.json --tag hello-profile:local
.artifacts/bin/nuplane-image verify hello-profile:local
```

Start the built image with `docker run --rm -p 127.0.0.1:8080:8080 hello-profile:local`. In another terminal, `curl --fail http://127.0.0.1:8080/demo/hello` returns `Hello from a NuGet feature.`

The [sample recipe](examples/hello.json) selects the base, [shell settings](examples/shells.json), and exact NuGet package versions. An empty `packages` object builds a profile without adding packages. Paths in the recipe are relative to the recipe file. Use the optional `nuGetConfig` to select feeds and source mappings. Keep credentials and application secrets in your build environment or runtime configuration.

- `plan` resolves the package graph and locks the base image, platform, shell settings hash, and package archive hashes. Review the lock alongside the recipe and shell settings.
- `build` restores in locked mode, checks the inputs, and copies the package archives, Nuplane manifests, and shell settings into the image. Build progress goes to stderr and the image reference and ID go to stdout as JSON.
- `verify` starts the image with networking disabled and waits for its Docker health check. In the stock host, that check activates the configured shells and checks that their requested features are present.

The stock host loads the baked packages from the image. Build and verification target one local Linux platform per invocation.

## Use a registry base

Set `pullBaseImage` in the recipe and use a fully qualified registry reference. Set `platform` when sharing a recipe across architectures. Otherwise, `plan` uses the Docker engine's Linux platform.

```json
{
  "schemaVersion": 1,
  "baseImage": "ghcr.io/valence-works/cshells-host:0.1.0-preview.2",
  "pullBaseImage": true,
  "platform": "linux/amd64",
  "shells": "shells.json",
  "packages": {}
}
```

Planning from a tag records the registry digest. Building pulls that approved digest for the locked platform, so the same lock works on another Docker engine even after the tag moves. A recipe can also name the digest directly. Both machines need access to the registry and to the NuGet sources used by the recipe. The CLI uses Docker's existing registry login and requires Docker Engine API 1.49 or newer for selecting a specific platform.

Leaving `pullBaseImage` unset keeps the local-image workflow and the version 1 lock format.

## Use from C#

Reference the library project or pack it with `dotnet pack src/Nuplane.ImageBuilder -o .artifacts/tools`.

```csharp
using Nuplane.ImageBuilder;

var builder = new ImageProfileBuilder();
await builder.PlanAsync("profile.json", "profile.lock.json", cancellationToken);

// Review the lock before building with it.
var result = await builder.BuildAsync("profile.json", "profile.lock.json",
    "my-profile:local", cancellationToken: cancellationToken);
await builder.VerifyAsync(result.ImageId, TimeSpan.FromMinutes(1), cancellationToken);
```

## Bring your own base image

A compatible Linux host advertises these OCI labels.

| Label | Value |
| --- | --- |
| `io.valenceworks.image-profile.contract` | `1` |
| `io.valenceworks.image-profile.deps` | The app’s published `.deps.json` path under `/app` |
| `io.valenceworks.image-profile.tfm` | The app’s target framework, such as `net10.0` |

Start with an empty `/app/profile`. The host consumes `shells.json`, `packages/`, `profile-desired.json`, and `nuplane.lock.json` from that directory. It loads the packages through Nuplane, applies the shell settings through CShells, and exposes a Docker health check for offline verification. The builder uses the host’s published dependency inventory to pin shared NuGet packages to host versions. See the [stock host](src/CShells.Host/Program.cs) for a working implementation of this contract.

## Roadmap

The local workbench covers profile authoring, build logs, and cargo inspection. A hosted developer portal could extend the same recipes and locks to shared package feeds, team image catalogs, and managed build workers.

## Publish a release

The release workflow packs `Nuplane.ImageBuilder` and `Nuplane.ImageBuilder.Tool`, then installs and checks the packed tool. A published GitHub release pushes both packages to NuGet.org and publishes `ghcr.io/valence-works/cshells-host:<version>` for Linux AMD64 and ARM64. The packages and image use the same release version, with any leading `v` removed. Mark preview tags such as `v0.1.0-preview.2` as prereleases on GitHub. A manual workflow run produces NuGet package artifacts. [Publish Image Builder release workflow](.github/workflows/publish-packages.yml)

Before publishing the first release, configure [NuGet.org Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) for owner `valence-works`, repository `nuplane-image-builder`, and workflow `publish-packages.yml`. Leave Environment blank and allow publishing new packages and versions for the two package IDs. Set `NUGET_ORG_USERNAME` in GitHub Actions to the corresponding NuGet.org username. The workflow accepts either a variable or a secret for that username and requests its publishing key through OIDC.
