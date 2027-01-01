"""Reviewed .NET 11 desktop project contracts. See desktop11.md for the source pins."""

WINFORMS_REVISION = "b49a70610a82133a395227d80efce1ed2c296131"

def _doc(sha256, targets = [], tasks = [], inputs = []):
    return dict(sha256 = sha256, targets = targets, tasks = tasks, inputs = inputs)

_FORMS = {
    "eng/FacadeAssemblies.props": _doc("e9531c2761addbf5a18562d46c078f68ddaafd50da1fe0f1b36c0a7ce03566ca", ["ResolveMatchingContract"]),
    "eng/packageContent.targets": _doc(
        "1bbb87f076254ff0dbd9549e170c0a7aa8382ce2c267bda15cfe368cbd9e830b",
        [
            "GetPackageContent",
            "CopyIntellisenseXmlsToTargetRefPath",
            "IncludeProjectReferencesWithPackAttributeInPackage",
        ],
    ),
    "eng/versioning.targets": _doc("d43765d8fa276277afb431863cae0f7394d5cc4f8c1ff0189c9da5b0c552df33", ["_WriteNonStringAssemblyInfoAttributes"]),
    "Directory.Build.targets": _doc(
        "354c81672918d2501b4850b5f5c68ec5997c14606601f8f5b1eefc554c2032e8",
        ["InstrumentModulesNoBuild", "GenerateCoverageResult"],
    ),
    "src/Accessibility/src/Accessibility.ilproj": _doc("6aa3ecc3a7493e671fecb58ed321c94f8044e6c8bac9bf9d1050d57e53429997", ["CompileDesignTime"]),
    "src/System.Drawing.Common/src/packaging.targets": _doc(
        "9c19d5bd4d4cd5ee3b2f97ffe9c679582b0907a53358699c205a3b53bde397bf",
        ["AddNETStandardCompatErrorFileForPackaging", "ChangeDocumentationFileForPackaging"],
    ),
}

_TOOLS = "eng/WpfArcadeSdk/tools/"
_SRC = "src/Microsoft.DotNet.Wpf/src/"

_WPF = {
    _TOOLS + "Signing.targets": _doc("32a9e8daad3ef47cbb348be589e85e44c41d9a315d935bfffede036e1224bc1e", ["ValidateUniqueKeyIdRequest"]),
    _TOOLS + "ApiCompat.targets": _doc(
        "1a61331b5ce4aad4f384d4e4557f95a25373854227b33488ff2b6fa8b6f92811",
        [
            "ResolveNetFrameworkApiCompatItems",
            "ResolveRefApiCompatItems",
            "WpfValidateApiCompatForNetFramework",
            "WpfValidateApiCompatForRef",
        ],
    ),
    _TOOLS + "InlineTasks.targets": _doc(
        "0d97fa5332ee638d593ba7df05923b3142d001565089963183434885a160837f",
        ["InstallWPFPreCommitGitHook"],
        tasks = ["FilterItem1ByItem2", "InstallWPFPreCommitGitHook"],
    ),
    _TOOLS + "Packaging.targets": _doc(
        "9538f4c8721c71b575c6b6ed289d159846f2359fa015bbf5ac1243f07b6d74f3",
        [
            "Pack",
            "PreparePackageAssets",
            "CopyPackageAssets",
            "IdentifyPackageAssets",
            "CreateContentFolder",
            "EnsureCreateContentFolderRunsBeforeNuspecDependsOn",
            "GenerateRuntimeJson",
        ],
    ),
    _TOOLS + "Publishing.targets": _doc(
        "ff0afd4177e804472c8bfe6d59482dcd0e06f1f9478fae063322b25e0a05600e",
        ["_CorePublish", "ReconfigureAssetManifestFileName"],
    ),
    _TOOLS + "ReferenceAssembly.targets": _doc(
        "a7ebc81d9d800ed37aafd147c48ee71e1e23356555dac06ebb3c538b32bb747c",
        [
            "EnsureReferenceAssemblyPrerequisites",
            "EnsureReferenceDestination",
            "CopyIntellisenseXmls",
            "CopyHandCraftedReferenceProjectsToRefDir",
        ],
    ),
    _TOOLS + "GenApi.targets": _doc("e8d647a09514fabbb8477b57de1e29c6937187268a831009b4d215a14ac142f3", ["EnsureGenAPITargetDirectory"]),
    _TOOLS + "RuntimeFrameworkReference.targets": _doc("22b46277c62efd846a6eca5f508e092b956ed77f39767bd9e7d1a941028b933f", ["UpdateOOBPacks"]),
    _TOOLS + "ProjectReferences.targets": _doc("b967dcf6c3339fc9d6795f926f588b56a0dc6d0bb20cfca71a8f06cee0043717", ["ClearReferenceCopyLocalPaths"]),
    _TOOLS + "SdkReferences.targets": _doc(
        "c2cc94a961191392efe407c4c15d112f2d3d7bf43a50c706c168c2e61a28ff29",
        [
            "GeneratePathPropertyforMicrosoftWindowsDesktopApp",
            "ResolveMicrosoftDotNetWpfGitHubReferences",
            "ResolveMicrosoftDotNetWpfDncEngReferencesForCpp",
            "SplitTargetFramework",
            "ResolveWinFormsReferences",
            "FilterImplicitAssemblyReferences",
        ],
    ),
    _TOOLS + "FixupProjectReferences.targets": _doc(
        "af4ccd5116d77a3e56f679c46a8de590a5190daeb823f5d59d9e8c9df5771361",
        ["DeDuplicateProjectReferenceWithConfiguration"],
    ),
    _TOOLS + "ExtendedAssemblyInfo.targets": _doc(
        "0388ef4bd96bf68a2dffc5805cdd43eba8c7a73a85747d05cff36f5fa4cc5c22",
        [
            "InitializeAssemblyAttributeInformation",
            "CreateGenerateAssemblyInfoFileProperty",
            "GenerateExtendedAssemblyInfo",
            "CoreGenerateExtendedAssemblyInfo",
        ],
        tasks = ["ParseExtendedAssemblyInfo"],
    ),
    _TOOLS + "Redist.targets": _doc("1fdbe049faf9521073ee5baf3af38a0d434bbd84abcab73c2c55e2547eb1c9cf", ["CopyRedistFile"]),
    _TOOLS + "WpfProjectReference.targets": _doc("6c3ad1da27ba6467cfa2896b72763de1037d3dc9629ad16f312be158d87e7ba7", ["EnsureWpfProjectReference"]),
    _TOOLS + "NoInternalTypeHelper.targets": _doc("d6443e0c18a93de0330b64ef7bd80f53fe51cda1231f41830d76df3e1745b940", ["_UpdateGeneratedFiles"]),
    _SRC + "WindowsBase/WindowsBase.csproj": _doc(
        "0862d8153257555c3aecbd6e7c4aa4085dbb355c55772c309e06a3f1f1bc74e2",
        ["GenerateSources"],
        inputs = [
            _TOOLS + "GenXmlStringTable.pl",
            _SRC + "WindowsBase/MS/Internal/IO/Packaging/PackageXmlNamespaces.txt",
            _SRC + "WindowsBase/MS/Internal/IO/Packaging/PackageXmlStrings.txt",
            _SRC + "WindowsBase/AvTraceMessages.xml",
            _SRC + "PresentationCore/AvTraceMessages.xml",
            _SRC + "PresentationFramework/AvTraceMessages.xml",
        ],
    ),
}

_BUILD_TASKS = _SRC + "PresentationBuildTasks"

def _mapping(ctx):
    if ctx.attr.project == "System.Windows.Forms":
        defaults = dict(documents = _FORMS, evaluationItems = ["PackageDownload", "NETStandardCompatError", "PackageValidationBaselineFrameworkToIgnore", "ApiCompatExcludeAttributesFile"])
        if ctx.attr.windows:
            # The source archive has no .git directory for Arcade's Release metadata.
            defaults["properties"] = {
                "NetFrameworkMinimum": "",
                "RepositoryCommit": WINFORMS_REVISION,
                "RepositoryType": "git",
                "RepositoryUrl": "https://github.com/dotnet/winforms",
            }
        config = {"projectDefaults": defaults}
    else:
        properties = {"RunRefApiCompat": "false", "PerlCommand": "/usr/bin/perl"}
        if ctx.attr.windows:
            properties.update(RunNetFrameworkApiCompat = "false", PerlCommand = ctx.attr.perl)
        docs = dict(_WPF)
        items = ["T4ParameterValues", "PackageDownload", "DefaultReferenceExclusion", "ExtendedAssemblyInfo", "MicrosoftPrivateWinFormsReference", "WpfProjectPath"]
        config = {"projectDefaults": dict(documents = docs, evaluationItems = items, properties = properties)}
        if ctx.attr.project == "PresentationBuildTasks":
            entry = _BUILD_TASKS + "/PresentationBuildTasks.csproj"
            docs[entry] = _doc(
                "391aaa797ed730e8090ae104dbcb182dc8a0fca56e0a82f12a144fc486f4b151",
                inputs = [_BUILD_TASKS + "/Resources/xlf/Strings.%s.xlf" % lang for lang in "cs de es fr it ja ko pl pt-BR ru tr zh-Hans zh-Hant".split(" ")],
            )
            items.extend(["PackagingAssemblyContent", "PackagingContent"])
            config["entryProperties"] = {entry: {"TargetFrameworks": "net11.0"}}
    output = ctx.actions.declare_file(ctx.label.name + ".json")
    ctx.actions.write(output, json.encode_indent(config) + "\n")
    return [DefaultInfo(files = depset([output]))]

desktop_mapping = rule(
    implementation = _mapping,
    attrs = {
        "project": attr.string(mandatory = True, values = ["System.Windows.Forms", "WindowsBase", "PresentationBuildTasks"]),
        "windows": attr.bool(),
        "perl": attr.string(),
    },
)
