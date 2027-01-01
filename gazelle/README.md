# Generate BUILD files with Gazelle

Use this optional module with a trusted .NET workspace. Gazelle runs [ProjectSync inspection](../docs/reference.md#inspect-a-workspace-msbuild_inspect) once with the registered SDK. By default it writes all project targets to the root `BUILD.bazel`. The core rules have no Go dependency.

## Set up a local checkout

Add both modules to the consumer's `MODULE.bazel`. Adjust the paths to your checkout. Keep an existing SDK declaration if you have one.

```starlark
bazel_dep(name = "rules_msbuild", version = "0.1.0")
bazel_dep(name = "rules_msbuild_gazelle", version = "0.1.0")
local_path_override(module_name = "rules_msbuild", path = "../msbuild-bazel")
local_path_override(module_name = "rules_msbuild_gazelle", path = "../msbuild-bazel/gazelle")

dotnet = use_extension("@rules_msbuild//msbuild:extensions.bzl", "dotnet")
dotnet.sdk(version = "11.0.101")
```

Start the root `BUILD.bazel` with the runner.

```starlark
load("@rules_msbuild_gazelle//:defs.bzl", "msbuild_gazelle")

msbuild_gazelle(name = "gazelle")
```

For Traversal, supply the SDK offline with `sdk_packages = ["@nuget//:microsoft.build.traversal__4.1.82"]` on the runner. Projects with package references need an existing [NuGet lock and repository](../docs/getting-started.md). The runner does not restore packages or update locks.

## Generate and check

For a workspace containing `Library.csproj`, `App.csproj` and `Tests.csproj`, run these commands from the root.

```sh
bazelisk run //:gazelle
bazelisk run //:gazelle -- --mode=diff
bazelisk build //:library
bazelisk run //:app
bazelisk test //:tests
```

Each target uses the lowercased project basename with punctuation replaced by underscores. The [project macros](../docs/reference.md#one-target-per-managed-project) share a contract. Rerun Gazelle after changing the project graph, inputs or file membership. Keep the generated comments so Gazelle knows which rules it owns. Use `# keep` on a rule or attribute to preserve it. Extra attributes such as `tags` and `visibility` survive regeneration.

## One package per project directory

Add `# gazelle:msbuild_layout per_project` to the root `BUILD.bazel`. Run Gazelle from the root to update all [project packages](../docs/reference.md#separate-bazel-packages) together. These commands assume `src/Library/Library.csproj`, `App/App.csproj` and `Tests/Tests.csproj`.

```sh
bazelisk run //:gazelle
bazelisk run //:gazelle -- --mode=diff
bazelisk build //src/Library:library
bazelisk run //App:app
bazelisk test //Tests:tests
```

Each project uses local source paths and direct dependency labels such as `//src/Library:library`. Projects referenced across packages are visible within the workspace. Gazelle adds `exports_files` for shared inputs in their owning directories, such as `//:global.json` and `//src:Directory.Build.props`. It reuses existing packages and handwritten exports. Use literal lists for `exports_files` when Gazelle also needs to export files in that package. It stops if a dynamic expression could cause duplicate exports. Projects in the same directory share a BUILD file.

This layout supports C#, F# and Visual Basic projects, including mixed-language dependencies. Include the SDK's implicit `FSharp.Core` reference in your NuGet lock when using F#.

For `TargetFrameworks`, Gazelle emits an ordered list such as `frameworks = ["net11.0", "net10.0"]` and includes the inputs and dependencies of every inner build. Binaries and tests run the first framework by default. To select another, add `framework = "net10.0",  # keep` to the rule. All inner builds must use the default output directories and agree on assembly name, output type and test settings.

The default `root` layout requires a single target framework per project and uses C# for groups. Whole-graph builds and Publish require this layout. When switching back, remove any subpackage boundaries under the root project's inputs first.

## Root directives

To change the configuration in the root layout, set `configuration = "Debug"` on the generated `contract` and rerun Gazelle. Inspection and opt-in publishing follow this setting. The default is `Release`.

| Put this comment in BUILD.bazel | Effect |
| --- | --- |
| `# gazelle:exclude vendor` | Exclude a directory or glob before MSBuild evaluates projects. Repeat as needed. |
| `# gazelle:msbuild_entry src/dirs.proj` | Follow the evaluated references from this entry. By default a root Traversal `dirs.proj` selects projects, otherwise all projects are included. |
| `# gazelle:msbuild_layout per_project` | Generate a BUILD file per project directory. The default `root` keeps all inputs in the root package. |
| `# gazelle:msbuild_mode whole` | Build the selected projects in one graph. The default `groups` uses one group per project. |
| `# gazelle:msbuild_publish true` | Add a Publish graph and a layout per application, such as `//:app_publish`. |
| `# gazelle:msbuild_package_lock @deps//:packages` | Override the default `@nuget//:packages` contract dependency. Collector labels use the same Bazel package as the lock. |

Duplicate target names within one package, unresolved references and inspection errors stop generation. Whole mode supports projects that need one graph, but custom bindings, platform packs and explicit test adapter directories still need manual configuration.

## Test the extension

From this directory run `bazelisk test //:msbuild_test` and `bash test.sh`. The integration script needs Bash, Bazelisk and jq. It keeps a failed workspace for inspection and prints its location at startup.
