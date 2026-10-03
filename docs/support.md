# Support and limits

The graph workflow is the sole backend. Baselines: SDK 10.0.400, Bazel 8.8.0/9.2.0.
Inputs, package inventories, generated products, tool layouts and output ownership
must be declared. MSBuild retains SDK/project semantics; custom task reads require
reviewed contracts. Sync does not trace arbitrary file access or acquire missing packages.

## Traversal projects

`Microsoft.Build.Traversal` **4.1.82** is pinned in the native fixture:
two coordinators, three compilations, SDK 10.0.400 / Linux ARM64, Bazel
8.8.0 and 9.2.0.
