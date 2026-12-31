# Package-backed web app

Five-project Razor/API web app with central NuGet package versions, offline Restore, `mappings.json`, Publish, and executable tests.

## Run

```sh
cp -R msbuild-bazel/examples/catalog-web my-catalog
cd my-catalog
bazel run //:app -- --urls http://127.0.0.1:5080
bazel test //:tests //:web_test //:published_test
bazel run //:published_app -- --smoke
```

Visit `/Index` or `/api/products`. `--smoke` starts an ephemeral loopback server, checks API/page/static endpoints, and exits.

## Refresh NuGet locks

After editing `Directory.Packages.props`, target frameworks, or SDK pins:

```sh
bazel run //:update_packages
bazel test //:tests //:web_test //:published_test
```

Commit `packages.lock.json`, `nuget.lock.json`, and `MODULE.bazel.lock`. See [Getting started](../../docs/getting-started.md) and [API reference](../../docs/reference.md).
