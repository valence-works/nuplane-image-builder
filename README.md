# Nuplane Image Builder

**This project is retired.** Use [Rivetline](https://github.com/valence-works/rivetline) to build images and [CShells Host](https://github.com/valence-works/cshells/tree/main/host) as the stock ASP.NET Core runtime.

| Previous component | Replacement |
| --- | --- |
| `Nuplane.ImageBuilder` | [ValenceWorks.Rivetline](https://www.nuget.org/packages/ValenceWorks.Rivetline) and the [SDK guide](https://github.com/valence-works/rivetline/blob/main/docs/sdk.md) |
| `Nuplane.ImageBuilder.Tool` and `nuplane-image` | [ValenceWorks.Rivetline.Cli](https://www.nuget.org/packages/ValenceWorks.Rivetline.Cli) and the [CLI quickstart](https://github.com/valence-works/rivetline/blob/main/docs/quickstart.md) |
| Web workbench and hosted Hello walkthrough | [Rivetline Studio](https://github.com/valence-works/rivetline/blob/main/docs/studio.md) |
| Stock image | [CShells Host](https://github.com/valence-works/cshells/tree/main/host) at `ghcr.io/valence-works/cshells-host` |

For a new build, use a [Rivetline recipe and lock](https://github.com/valence-works/rivetline/blob/main/docs/recipe-and-lock.md). Select a base by digest, review the resolved packages and verify the image before publication. Rivetline has its own recipe format.

Existing [releases](https://github.com/valence-works/nuplane-image-builder/releases), packages, image digests and [historical instructions](https://github.com/valence-works/nuplane-image-builder/blob/db86fadd92aea38d9d0711acade0e4205cb73fc2/README.md) remain available for pinned builds. This repository no longer publishes packages or images.

[Nuplane](https://github.com/valence-works/nuplane) continues to resolve and load packages at runtime. See the [retirement record](https://github.com/valence-works/nuplane-image-builder/issues/1) for the cutover evidence.

<a id="open-the-web-workbench"></a>
## Historical workbench instructions

For a pinned Image Builder checkout, see the [original local workbench instructions](https://github.com/valence-works/nuplane-image-builder/blob/db86fadd92aea38d9d0711acade0e4205cb73fc2/README.md#open-the-web-workbench).
