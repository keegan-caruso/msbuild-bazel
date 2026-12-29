# Third-party material

The root [MIT license](LICENSE) covers only this project's original code and docs, not third-party material.

## Tools and qualification dependencies

Bootstrap and qualification scripts download .NET SDK/MSBuild, Bazel, Buildifier, 7-Zip, NuGet packages, and pinned upstream sources; each remains under its own license/notice. Package locks, source revisions, and artifact hashes record provenance only, not redistribution rights. Downloaded tools and upstream checkouts are not part of this source distribution.

Graph and artifact tooling bootstraps copy MSBuild, NuGet, and System.CommandLine support assemblies from the SDK into ignored build outputs. Native helper archives distribute ArtifactTools with .NET Native AOT runtime code, NuGet.Versioning, and System.CommandLine. Older releases also include Tooling and a separate BuildLauncher. Each archive includes the project license and the pinned SDK and runtime pack licenses and third-party notices under `licenses/`. The SDK and managed MSBuild runner are separate inputs.
