"""Fetch the signed archives for the locked, contributor-only xUnit project."""

# NuGet contentHash covers the unsigned content. Bazel verifies the downloaded archive.
_ARCHIVES = {
    "microsoft.applicationinsights.2.23.0.nupkg": "e6c7f76e0ec26598c7b1e2be1777e839c84486655e8a878fc4c655bd2e918dbd",
    "microsoft.bcl.asyncinterfaces.6.0.0.nupkg": "e3df87fe2170a7e01f0880af59caa8f6eb380b3c40a4f282dfb43912aaf0f895",
    "microsoft.testing.extensions.telemetry.2.3.3.nupkg": "0e8a35200c270e56eaca0d90ea9f3646e618010ed59099d8e0f9fd30366a08eb",
    "microsoft.testing.extensions.trxreport.abstractions.2.3.3.nupkg": "6008074b70742f046f2077abdbce50b92ad808ee45712a405daccbe693470786",
    "microsoft.testing.platform.2.3.3.nupkg": "b07d00cab5f49f2d0981592044baef3d720a079e6941601c7790044584b3174a",
    "microsoft.testing.platform.msbuild.2.3.3.nupkg": "25e537fbc39e6ce0c0da4e8a4a8ae6d8fee98ae41945d4b586124a03075f4890",
    "microsoft.win32.registry.5.0.0.nupkg": "f64ca53c67ca65ce7cc85a8d29aefbb2da2672836731e1115e8cd62730dc5080",
    "system.security.accesscontrol.6.0.1.nupkg": "462e26f796417e8a4350655a85bbd4233b94cbd0f7150c1c5e9acfd88e885141",
    "xunit.analyzers.2.0.0.nupkg": "9d040d284a972ac50dc6b149cbd7f76933f30b03e9214903b1dcd7d117b308af",
    "xunit.v3.assert.4.0.0.nupkg": "58e041a132ba8092aa78779616fe953ae2e5ec9102e2b480bf6776a9297d51d1",
    "xunit.v3.common.4.0.0.nupkg": "165a769dce914cf894744c76c641d84ec12687d366a2823bf11021d4c471f25b",
    "xunit.v3.core.mtp-v2.4.0.0.nupkg": "6a3f3397f6b0104e2fb55e0f8bd97d409210525eb3c73d497efd716a29dcc4b2",
    "xunit.v3.extensibility.core.4.0.0.nupkg": "6e489a237720169f91ba59b0d801495a28cdc956399995afa69f7aaea0992c11",
    "xunit.v3.mtp-v2.4.0.0.nupkg": "b131a89b59141ce5dd1ad89a736e0e2e959a44d5951d596e548d0c7a31825507",
    "xunit.v3.runner.common.4.0.0.nupkg": "328c2a49436464bf54c40d5e544922f72252b9bc8dbcd322dfead5e52420bb94",
    "xunit.v3.runner.inproc.console.4.0.0.nupkg": "1446b39b1c6f43662993d71a53d51597b6ff5849f4f9369e42a0f5808f7189a5",
}

def _fetch(ctx):
    packages = json.decode(ctx.read(ctx.attr.lock))["dependencies"]["net11.0"]
    if len(packages) != len(_ARCHIVES):
        fail("Update test archive hashes to match packages.lock.json")
    for package, entry in packages.items():
        name = package.lower()
        version = entry["resolved"]
        filename = name + "." + version + ".nupkg"
        ctx.download(
            url = "https://api.nuget.org/v3-flatcontainer/%s/%s/%s" % (name, version, filename),
            output = filename,
            sha256 = _ARCHIVES[filename],
        )
    ctx.file("BUILD.bazel", 'filegroup(name="archives",srcs=glob(["*.nupkg"]),visibility=["//visibility:public"])')

test_packages = repository_rule(
    implementation = _fetch,
    attrs = {"lock": attr.label(mandatory = True)},
)
