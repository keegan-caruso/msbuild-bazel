"""Compare SDK artifact sets without expanding transitive depsets at consumers."""

visibility(["//msbuild", "//msbuild/testing"])

RunnerSdkInfo = provider("SDK artifact identity used to build a GraphBuild runner.", fields = ["dotnet", "sdk", "sdk_identity"])

def same_sdk(left, right):
    """Compare shared SDKs first, then their ordering-independent artifact maps.

    Args:
        left: Toolchain or provider with sdk and sdk_identity fields.
        right: Toolchain or provider with sdk and sdk_identity fields.

    Returns:
        Whether both describe the same declared SDK artifacts.
    """
    return left.sdk == right.sdk or left.sdk_identity == right.sdk_identity
