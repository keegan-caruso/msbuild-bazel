# Resume the upstream repository graph from Bazel's immutable package trees.
# Keep all project references so that NuGet mappings, tool extraction and
# package version discovery still follow the VMR's transitive dependencies.
sha256sum -c <<'HASHES'
a6a2c1a048b268be71d8f0610ed03ca57674d62924013840815b2229eccacfac  repo-projects/Directory.Build.targets
HASHES
mkdir -p completed
# The sandbox can present both tree roots and individual files as symlinks.
for tree in "$RULES_MSBUILD_SDK_INPUTS"/*; do
    cp -RL --no-preserve=mode "$tree"/. .
    for manifest in "$tree"/artifacts/obj/manifests/Release/*; do
        test -d "$manifest"
        mkdir "completed/${manifest##*/}"
    done
done
test -d completed/runtime
# Re-run repository metadata targets, but never invoke a cached repo's build.
sed -i '/<Target Name="RepoBuild"/,/DependsOnTargets=/s|Condition="|Condition="!Exists(\x27$(RepoRoot)completed/$(RepositoryName)\x27) and |' repo-projects/Directory.Build.targets

component=all
if test -d "$RULES_MSBUILD_SDK_INPUTS/compiler"; then
    test -d completed/fsharp
    test -d completed/roslyn
    test -d completed/msbuild
    test -d completed/aspnetcore
else
    # Visit all SDK dependencies, deferring SDK compilation and publishing.
    disable_vmr_publish
    sha256sum -c <<'HASHES'
fb205e9762588282c4de554b1c00a311f2f37e7619d9cccb97006e4163a5ce12  repo-projects/sdk.proj
HASHES
    sed -i '/^<Project /a\  <PropertyGroup><IsUtilityProject>true</IsUtilityProject></PropertyGroup>' repo-projects/sdk.proj

    case "$component" in
        fsharp)
            select_vmr_entry fsharp
            sha256sum -c <<'HASHES'
01231a92ef09d83ae767621553993284cdeb7f6924f53b9b9a9c29d65516a60b  repo-projects/fsharp.proj
HASHES
            required=(fsharp)
            ;;
        compiler)
            sed -i '/RepositoryReference Include="fsharp"/d' repo-projects/sdk.proj
            required=(roslyn msbuild aspnetcore)
            ;;
        all)
            component=compiler
            required=(roslyn msbuild aspnetcore fsharp)
            ;;
    esac
    finish_component() {
        for name in "${required[@]}"; do
            grep -F "Building $name...done" repositories.log
        done
        if grep -E 'Building (sdk|runtime)\.\.\.done' repositories.log; then exit 1; fi
        # Emit only new products. Assembly receives every tree.
        local out=result/$component
        mkdir -p "$out/artifacts/obj"
        mv artifacts/{packages,assets} "$out/artifacts/"
        mv artifacts/obj/manifests "$out/artifacts/obj/"
        (cd "$RULES_MSBUILD_SDK_INPUTS/runtime" && find -L artifacts -type f -print0) |
            (cd "$out" && xargs -0 -r rm --)
        find "$out" -depth -type d -empty -delete
    }
fi
