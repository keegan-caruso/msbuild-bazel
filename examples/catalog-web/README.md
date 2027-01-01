# Package-backed web app

Five-project Razor/API web app with central NuGet package versions, offline Restore, `mappings.json`, Publish, and executable tests.

```sh
cp -R msbuild-bazel/examples/catalog-web my-catalog
cd my-catalog
bazel run //:app -- --urls http://127.0.0.1:5080   # /Index, /api/products
bazel test //:tests //:web_test //:published_test
bazel run //:published_app -- --smoke
```

Refresh locks after editing `Directory.Packages.props`, TFMs, or SDK pins (`bazel run //:update_packages`) and commit `packages.lock.json`, `nuget.lock.json`, and `MODULE.bazel.lock`. See [Getting started](../../docs/getting-started.md).
