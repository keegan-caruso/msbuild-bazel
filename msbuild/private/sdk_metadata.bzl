"""SDK/runtime archive validation and locked metadata resolution."""

load(":sdk_repositories.bzl", "SDK_PLATFORMS")

def validate_sdk_tag(sdk):
    """Reject conflicting dotnet.sdk attributes before any metadata I/O.

    Args:
        sdk: Module extension SDK tag.
    """
    if bool(sdk.version) == bool(sdk.global_json):
        fail("Specify exactly one of sdk.version or sdk.global_json")
    if not sdk.source and (sdk.components or sdk.split_fsharp):
        fail("components and split_fsharp require source = True")
    if sdk.split_fsharp and not sdk.components:
        fail("split_fsharp requires components = True")
    source_build = sdk.source or sdk.runtime == "standalone"
    if sdk.releases_json and (source_build or sdk.metadata_urls):
        fail("releases_json selects a pinned, downloaded SDK and cannot be combined with source, standalone runtime or metadata_urls")
    if source_build and sdk.metadata_urls:
        fail("Source builds use pinned inputs. Remove metadata_urls or use the downloaded SDK.")

def standalone_source(tag, runtime_only):
    """Validate a source tag before declaring its repositories.

    Args:
        tag: A pinned SDK or runtime declaration.
        runtime_only: Whether this selects only a runtime.

    Returns:
        True for a standalone runtime and False for the VMR.
    """
    valid_platform = tag.platforms in [["linux-arm64"], ["linux-x64"]]
    if runtime_only and (tag.kind in ["coreclr", "aspnetcore-standalone"] or (not tag.kind and tag.version == "10.0.16")):
        if tag.version not in ["10.0.16", "11.0.1"] or not valid_platform:
            fail("dotnet.runtime(source = True) supports only 10.0.16 and 11.0.1 for standalone linux-arm64 or linux-x64")
        if tag.kind == "aspnetcore-standalone" and tag.version != "11.0.1":
            fail("Standalone ASP.NET Core requires 11.0.1")
        return True
    version = "11.0.1" if runtime_only else "11.0.101"
    kind = "runtime(source = True)" if runtime_only else "sdk for source builds"
    if tag.version != version or not valid_platform:
        fail('dotnet.%s supports only version %s with platforms = ["linux-arm64"] or ["linux-x64"]' % (kind, version))
    return False

def sdk_version(value):
    """Validate an exact version without a catalog allowlist.

    Args:
        value: SDK or runtime version.

    Returns:
        The validated version.
    """
    if type(value) != "string" or not value or any([c not in "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.-+" for c in value.elems()]):
        fail("SDK/runtime versions must be explicit safe version strings")
    return value

def sdk_platforms(platforms):
    """Validate supported, unique archive platforms.

    Args:
        platforms: Requested runtime identifiers.
    """
    if not platforms or len(platforms) != len({p: True for p in platforms}):
        fail("SDK platforms must be nonempty and unique")
    for platform in platforms:
        if platform not in SDK_PLATFORMS:
            fail("Unsupported SDK platform: " + platform)

def sdk_download(archive):
    """Validate a locked archive declaration.

    Args:
        archive: URLs and SRI integrity.

    Returns:
        The validated declaration.
    """
    if type(archive) != "dict" or sorted(archive.keys()) != ["integrity", "urls"]:
        fail("SDK archives require exactly urls and integrity")
    urls = archive["urls"]
    integrity = archive["integrity"]
    if type(urls) != "list" or not urls or any([type(url) != "string" or not url or any([c in url for c in ["\n", "\r", "\000"]]) for url in urls]):
        fail("SDK archive URLs must be nonempty strings")
    if type(integrity) != "string" or not integrity or not (integrity.startswith("sha256-") or integrity.startswith("sha512-")):
        fail("SDK archives require SHA-256 or SHA-512 integrity")
    return archive

def sdk_selection(sdk):
    """Validate a recorded SDK selection.

    Args:
        sdk: Runtime version and archive declarations.

    Returns:
        The validated selection.
    """
    if type(sdk) != "dict" or sorted(sdk.keys()) != ["platforms", "runtime"] or type(sdk["platforms"]) != "dict":
        fail("SDK facts require runtime and platforms")
    sdk_version(sdk["runtime"])
    sdk_platforms(sdk["platforms"].keys())
    for archive in sdk["platforms"].values():
        sdk_download(archive)
    return sdk

def _integrity(hex_digest, kind = "SDK"):
    if type(hex_digest) != "string" or len(hex_digest) != 128 or any([c not in "0123456789abcdefABCDEF" for c in hex_digest.elems()]):
        fail("Release metadata %s hash must be SHA-512 hex" % kind)
    alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    result = []
    for offset in range(0, 128, 6):
        chunk = hex_digest[offset:offset + 6]
        number = int(chunk + "0" * (6 - len(chunk)), 16)
        result.extend([alphabet[number // 262144], alphabet[number // 4096 % 64], alphabet[number // 64 % 64] if len(chunk) >= 4 else "=", alphabet[number % 64] if len(chunk) == 6 else "="])
    return "sha512-" + "".join(result)

def _archives(component, version, platforms, kind):
    archives = {}
    for platform in sorted(platforms):
        # Windows publishes installers and ZIPs. ASP.NET also lists composite
        # runtimes and targeting packs, so select that complete archive exactly.
        suffix = ".zip" if platform.startswith("win-") else ".tar.gz"
        if kind == "aspnetcore":
            candidates = [file for file in component.get("files", []) if file.get("rid") == platform and file.get("name") == "aspnetcore-runtime-" + platform + suffix]
        else:
            candidates = [file for file in component.get("files", []) if file.get("rid") == platform and file.get("name", "").startswith("dotnet-%s-" % kind.lower()) and file.get("name", "").endswith(suffix)]
        if len(candidates) != 1:
            fail("Release metadata must identify one %s archive for %s / %s" % (kind, version, platform))
        file = candidates[0]
        archives[platform] = sdk_download({"urls": [file.get("url")], "integrity": _integrity(file.get("hash"), kind)})
    return archives

def _version_key(version):
    # SDK feature bands are the hundreds digit of the patch component. SemVer
    # prerelease identifiers compare numerically where possible; release wins.
    core = version.split("+")[0].split("-", 1)
    numbers = core[0].split(".")
    if len(numbers) != 3 or any([not n or any([c not in "0123456789" for c in n.elems()]) for n in numbers]):
        fail("SDK selection requires a three-part numeric version: " + version)
    pre = []
    if len(core) == 2:
        for identifier in core[1].split("."):
            if not identifier:
                fail("Invalid SDK prerelease version: " + version)
            numeric = all([c in "0123456789" for c in identifier.elems()])
            pre.append((0, int(identifier)) if numeric else (1, identifier))
    return (int(numbers[0]), int(numbers[1]), int(numbers[2]), 1 if len(core) == 1 else 0, pre)

def sdk_policy_version(version, request):
    """Validate a selected SDK against a requested policy, including locked facts.

    Args:
        version: Exact selected SDK version.
        request: global.json SDK settings.

    Returns:
        The validated version.
    """
    sdk_version(version)
    selected = _version_key(version)
    minimum = _version_key(request["version"])
    policy = request["rollForward"]
    if (selected < minimum or selected[:2] != minimum[:2] or
        (policy != "latestFeature" and selected[2] // 100 != minimum[2] // 100) or
        (policy == "disable" and version != request["version"]) or
        (selected[3] == 0 and not request["allowPrerelease"])):
        fail("SDK selection does not satisfy global.json: " + version)
    return version

def select_sdk_version(text, request):
    """Resolve a policy among published SDKs, never ambient installations.

    Args:
        text: Release metadata JSON for the requested major/minor channel.
        request: global.json SDK settings.

    Returns:
        An exact version to persist in native lockfile facts.
    """
    metadata = json.decode(text)
    if type(metadata) != "dict" or type(metadata.get("releases")) != "list":
        fail("Expected .NET releases.json metadata")
    minimum = _version_key(request["version"])
    candidates = {}
    for release in metadata["releases"]:
        for sdk in [release.get("sdk", {})] + release.get("sdks", []):
            version = sdk.get("version")
            if version == None:
                continue
            key = _version_key(sdk_version(version))
            if key < minimum or key[:2] != minimum[:2] or (key[3] == 0 and not request["allowPrerelease"]):
                continue
            if request["rollForward"] != "latestFeature" and key[2] // 100 != minimum[2] // 100:
                continue
            candidates[version] = key
    if request["rollForward"] in ["disable", "patch"] and request["version"] in candidates:
        return request["version"]
    if request["rollForward"] == "disable" or not candidates:
        fail("Release metadata has no SDK satisfying global.json " + request["version"] + " / " + request["rollForward"])
    return sorted([(key, version) for version, key in candidates.items()])[-1][1]

def resolve_sdk(text, version, platforms):
    """Select archive hashes without executing the SDK or selecting latest.

    Args:
        text: Release metadata JSON.
        version: Exact SDK version.
        platforms: Requested archive platforms.

    Returns:
        Runtime version and selected archive declarations.
    """
    metadata = json.decode(text)
    if type(metadata) != "dict" or type(metadata.get("releases")) != "list":
        fail("Expected .NET releases.json metadata")
    matches = []
    for release in metadata["releases"]:
        for sdk in [release.get("sdk", {})] + release.get("sdks", []):
            if sdk.get("version") == version and sdk not in matches:
                matches.append(sdk)
    if len(matches) != 1:
        fail("Release metadata must identify exactly one SDK %s" % version)
    sdk = matches[0]
    runtime = sdk_version(sdk.get("runtime-version"))
    return {"runtime": runtime, "platforms": _archives(sdk, version, platforms, "SDK")}

def runtime_selection(runtime):
    """Validate locked runtime archive facts.

    Args:
        runtime: Archive declarations by platform.

    Returns:
        The validated selection.
    """
    if type(runtime) != "dict" or sorted(runtime.keys()) != ["platforms"] or type(runtime["platforms"]) != "dict":
        fail("Runtime facts require platforms")
    sdk_platforms(runtime["platforms"].keys())
    for archive in runtime["platforms"].values():
        sdk_download(archive)
    return runtime

def resolve_runtime(text, version, platforms, kind = "runtime"):
    """Select CoreCLR or complete ASP.NET runtime archives.

    Args:
        text: Release metadata JSON.
        version: Exact runtime version.
        platforms: Requested archive platforms.
        kind: runtime (CoreCLR) or aspnetcore distribution.

    Returns:
        Archive declarations by platform.
    """
    metadata = json.decode(text)
    if type(metadata) != "dict" or type(metadata.get("releases")) != "list":
        fail("Expected .NET releases.json metadata")
    matches = []
    for release in metadata["releases"]:
        runtime = release.get("aspnetcore-runtime" if kind == "aspnetcore" else "runtime", {})
        if runtime.get("version") == version and runtime not in matches:
            matches.append(runtime)
    if len(matches) != 1:
        fail("Release metadata must identify exactly one %s %s" % (kind, version))
    return {"platforms": _archives(matches[0], version, platforms, kind)}
