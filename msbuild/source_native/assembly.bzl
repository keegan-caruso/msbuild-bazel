"""Build the sealed SDK root without running Debian maintainer scripts."""

load("//msbuild/private:native_toolchain.bzl", "SEALED_SDK_ACCOUNT_FILES", "bootstrap_native_packages")

def assemble(name, packages, controller, architecture = "arm64", sdk = True):
    """Assemble the SDK archive and standalone Bubblewrap from pinned Debian packages.

    Args:
        name: Label for the resulting archive.
        controller: Explicit downloaded SDK provider for the package assembler.
        architecture: arm64 or x64.
        sdk: Add VMR certificate and account defaults.
        packages: Mapping of downloaded .deb labels to SHA-256 digests.
    """
    constraints = [Label("@platforms//os:linux"), Label("@platforms//cpu:" + {"arm64": "aarch64", "x64": "x86_64"}[architecture])]
    archive_symlinks = {"bin": "usr/bin", "lib": "usr/lib", "sbin": "usr/sbin"}
    if architecture == "x64":
        archive_symlinks["lib64"] = "usr/lib64"
    if sdk:
        archive_symlinks["usr/lib/ssl/cert.pem"] = "../../../etc/ssl/certs/ca-certificates.crt"
    bootstrap_native_packages(
        name = "root",
        packages = packages,
        controller = controller,
        archive = True,
        export_bwrap = True,
        sealed_defaults = True,
        exclude_prefixes = ["usr/lib/ssl/cert.pem"] if sdk else [],
        archive_symlinks = archive_symlinks,
        archive_empty_dirs = ["source", "proc", "dev", "tmp"],
        archive_files = SEALED_SDK_ACCOUNT_FILES if sdk else {},
        ca_certificates_bundle = "etc/ssl/certs/ca-certificates.crt" if sdk else "",
        exec_compatible_with = constraints,
    )
    native.filegroup(name = name, srcs = [":root"], output_group = "archive", visibility = ["//visibility:public"])
    native.filegroup(name = "bwrap", srcs = [":root"], output_group = "bwrap", visibility = ["//visibility:public"])
