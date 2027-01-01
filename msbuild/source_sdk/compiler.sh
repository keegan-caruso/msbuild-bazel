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

component=${RULES_MSBUILD_SDK_COMPONENT:?Expected SDK component}
if [[ $component == assemble ]]; then
    test -d completed/fsharp
    test -d completed/roslyn
    test -d completed/msbuild
    test -d completed/aspnetcore
else
    disable_vmr_publish
    case "$component" in
        fsharp)
            select_vmr_entry fsharp
            sha256sum -c <<'HASHES'
01231a92ef09d83ae767621553993284cdeb7f6924f53b9b9a9c29d65516a60b  repo-projects/fsharp.proj
HASHES
            required=(fsharp)
            ;;
        aspnetcore)
            select_vmr_entry aspnetcore
            required=(aspnetcore)
            ;;
        compiler|combined)
            # Walk the SDK graph through ASP.NET Core, deferring both builds.
            # The VMR resolves its own project references, including transitives.
            cat > compiler.targets <<'TARGETS'
  <PropertyGroup Condition="'$(RepositoryName)' == 'sdk' or '$(RepositoryName)' == 'aspnetcore'">
    <IsUtilityProject>true</IsUtilityProject>
  </PropertyGroup>
  <!-- Only the SDK consumes WindowsDesktop. Roslyn still needs WPF and WinForms. -->
  <ItemGroup Condition="'$(RepositoryName)' == 'sdk'">
    <RepositoryReference Remove="windowsdesktop" />
  </ItemGroup>
  <Target Name="ExportAspNetCoreInputs" AfterTargets="PrepareRepositoryReferences" Condition="'$(RepositoryName)' == 'aspnetcore'">
    <WriteLinesToFile File="$(RepoRoot)aspnetcore.inputs" Lines="@(TransitiveRepositoryReference)" Overwrite="true" />
  </Target>
TARGETS
            required=(roslyn msbuild nuget-client)
            if [[ $component == compiler ]]; then
                cat >> compiler.targets <<'TARGETS'
  <ItemGroup Condition="'$(RepositoryName)' == 'sdk'">
    <RepositoryReference Remove="fsharp" />
  </ItemGroup>
TARGETS
            else
                component=compiler
                required+=(fsharp)
            fi
            # Import before the pinned targets convert items to ProjectReference.
            sed -i '1r compiler.targets' repo-projects/Directory.Build.targets
            ;;
        *) exit 2 ;;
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
        for tree in "$RULES_MSBUILD_SDK_INPUTS"/*; do
            (cd "$tree" && find -L artifacts -type f -print0) |
                (cd "$out" && xargs -0 -r rm --)
        done
        find "$out" -depth -type d -empty -delete
        if [[ $component == compiler ]]; then
            # Split packages, assets and manifests together by repository.
            # Asset folders may use different casing (e.g. WindowsDesktop).
            test -s aspnetcore.inputs
            test ! -d "$out/artifacts/obj/manifests/Release/windowsdesktop"
            test ! -d "$out/artifacts/obj/manifests/Release/aspnetcore"
            (
                cd "$out"
                for path in artifacts/{obj/manifests,assets}/Release/* artifacts/packages/Release/*/*; do
                    [[ -d $path ]] || continue
                    if ! grep -Fxiq "${path##*/}" ../../aspnetcore.inputs; then
                        mkdir -p "../sdkdeps/${path%/*}"
                        mv "$path" "../sdkdeps/$path"
                    fi
                done
                for name in roslyn msbuild nuget-client; do
                    test -d "artifacts/obj/manifests/Release/$name"
                done
            )
        fi
    }
fi
