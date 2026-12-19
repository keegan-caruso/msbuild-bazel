# Resume the upstream repository graph from Bazel's immutable package trees.
# Keep all project references so that NuGet mappings, tool extraction and
# package version discovery still follow the VMR's transitive dependencies.
sha256sum -c <<'HASHES'
a6a2c1a048b268be71d8f0610ed03ca57674d62924013840815b2229eccacfac  repo-projects/Directory.Build.targets
HASHES
mkdir -p completed
for tree in /tmp/sdk-inputs/*; do
    cp -R --no-preserve=mode "$tree"/. .
    for manifest in "$tree"/artifacts/obj/manifests/Release/*; do
        test -d "$manifest"
        mkdir "completed/${manifest##*/}"
    done
done
test -d completed/runtime
# Re-run repository metadata targets, but never invoke a cached repo's build.
sed -i '/<Target Name="RepoBuild"/,/DependsOnTargets=/s|Condition="|Condition="!Exists(\x27/source/completed/$(RepositoryName)\x27) and |' repo-projects/Directory.Build.targets

component=all
if test -d /tmp/sdk-inputs/compiler; then
    test -d completed/fsharp
    test -d completed/roslyn
    test -d completed/msbuild
    test -d completed/aspnetcore
else
    # Visit all SDK dependencies, deferring SDK compilation and publishing.
    sha256sum -c <<'HASHES'
df2d47c986323efd7bc4b416c96822c1622ce830d8243b1cc33cc9f7f79ec7c2  build.sh
9d7158ac6afb7d69365a57c13c1c46d184567230e86d04ae50a5b15761e0e347  build.proj
fb205e9762588282c4de554b1c00a311f2f37e7619d9cccb97006e4163a5ce12  repo-projects/sdk.proj
HASHES
    sed -i 's|/p:Publish=true|/p:Publish=false|' build.sh
    sed -i '/finish-source-only.proj/d' build.proj
    sed -i '/^<Project /a\  <PropertyGroup><IsUtilityProject>true</IsUtilityProject></PropertyGroup>' repo-projects/sdk.proj

    case "$component" in
        fsharp)
            sha256sum -c <<'HASHES'
6934d14f378df34fc061b951a16c5fd27fb0ba0e8854ebdab419097747427b5c  repo-projects/dotnet.proj
01231a92ef09d83ae767621553993284cdeb7f6924f53b9b9a9c29d65516a60b  repo-projects/fsharp.proj
HASHES
            sed -i 's/Include="sdk" Condition/Include="fsharp" Condition/' repo-projects/dotnet.proj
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
        (cd /tmp/sdk-inputs/runtime && find artifacts -type f -print0) |
            (cd "$out" && xargs -0 -r rm --)
        find "$out" -depth -type d -empty -delete
    }
fi
