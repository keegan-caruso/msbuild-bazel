"""Build the sealed SDK root without running Debian maintainer scripts."""

load("//msbuild/private:native_toolchain.bzl", "bootstrap_native_packages")

def assemble(name, packages, architecture = "arm64", sdk = True):
    """Assemble the SDK archive and standalone Bubblewrap from pinned Debian packages.

    Args:
        name: Label for the resulting archive.
        architecture: arm64 or x64.
        sdk: Add VMR certificate and account defaults.
        packages: Mapping of downloaded .deb labels to SHA-256 digests.
    """
    aliases = {
        "etc/localtime": "usr/share/zoneinfo/Etc/UTC",
        "usr/bin/sh": "usr/bin/bash",
        "usr/bin/cc": "usr/bin/gcc",
        "usr/bin/c++": "usr/bin/g++",
        "usr/bin/awk": "usr/bin/mawk",
        "usr/sbin/rmt": "usr/sbin/rmt-tar",
    }
    for tool in ["clang", "clang++", "clang-cpp", "lld", "ld.lld", "llvm-ar", "llvm-nm", "llvm-objcopy", "llvm-objdump", "llvm-ranlib", "llvm-readelf", "llvm-strip", "llvm-config", "llvm-profdata"]:
        aliases["usr/bin/" + tool] = "usr/bin/" + tool + "-18"
    constraints = [Label("@platforms//os:linux"), Label("@platforms//cpu:" + {"arm64": "aarch64", "x64": "x86_64"}[architecture])]
    bootstrap_native_packages(
        name = "root",
        packages = packages,
        archive = True,
        exclude_prefixes = ["usr/share/locale", "usr/share/man", "usr/share/info", "usr/share/doc"] + (["usr/lib/ssl/cert.pem"] if sdk else []),
        symlinks = aliases,
        exec_compatible_with = constraints,
    )
    native.filegroup(name = "bundle", srcs = [":root"], output_group = "archive")

    # Keep the link-preserving tar from ArtifactTools. Append only the
    # files normally supplied by package configuration and mount points.
    extra = "etc/passwd etc/group etc/nsswitch.conf etc/ssl/certs/ca-certificates.crt usr/lib/ssl/cert.pem" if sdk else ""
    native.genrule(
        name = "package_root",
        srcs = [":bundle", ":root"],
        message = "Packaging compiler tools and Bubblewrap for the .NET build",
        outs = ["native.tar", "bwrap"],
        cmd = """
set -euo pipefail
export LC_ALL=C
umask 022
scratch=$$(mktemp -d)
trap 'rm -rf "$$scratch"' EXIT
cp "$(location :root)/usr/bin/bwrap" "$(@D)/bwrap"
chmod 755 "$(@D)/bwrap"
mkdir -p "$$scratch"/{source,proc,dev,tmp,usr/lib/ssl,etc/ssl/certs}
for dir in bin lib sbin; do ln -s "usr/$$dir" "$$scratch/$$dir"; done
""" + ("""find -L "$(location :root)/usr/share/ca-certificates" -type f -name '*.crt' | sort | xargs cat > "$$scratch/etc/ssl/certs/ca-certificates.crt"
test -s "$$scratch/etc/ssl/certs/ca-certificates.crt"
ln -s ../../../etc/ssl/certs/ca-certificates.crt "$$scratch/usr/lib/ssl/cert.pem"
printf '%s\\n' 'root:x:0:0:root:/tmp:/bin/bash' 'builder:x:1000:1000:Build user:/tmp:/bin/bash' > "$$scratch/etc/passwd"
printf '%s\\n' 'root:x:0:' 'builder:x:1000:' > "$$scratch/etc/group"
printf '%s\\n' 'passwd: files' 'group: files' 'hosts: files dns' > "$$scratch/etc/nsswitch.conf"
""" if sdk else "") + ("""ln -s usr/lib64 "$$scratch/lib64"
""" if architecture == "x64" else "") + """
cat "$(location :bundle)" > "$(@D)/native.tar"
tar --format=ustar --mtime=@0 --numeric-owner --owner=0 --group=0 -rf "$(@D)/native.tar" -C "$$scratch" bin lib sbin source proc dev tmp """ + extra + (" lib64" if architecture == "x64" else ""),
        exec_compatible_with = constraints,
        visibility = ["//visibility:public"],
    )
    native.filegroup(name = name, srcs = [":native.tar"], visibility = ["//visibility:public"])
