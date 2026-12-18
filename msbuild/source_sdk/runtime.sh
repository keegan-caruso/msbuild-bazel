# Select the runtime closure using the VMR's own repository references.
sha256sum -c <<'HASHES'
df2d47c986323efd7bc4b416c96822c1622ce830d8243b1cc33cc9f7f79ec7c2  build.sh
9d7158ac6afb7d69365a57c13c1c46d184567230e86d04ae50a5b15761e0e347  build.proj
6934d14f378df34fc061b951a16c5fd27fb0ba0e8854ebdab419097747427b5c  repo-projects/dotnet.proj
HASHES
sed -i 's|/p:Publish=true|/p:Publish=false|' build.sh
sed -i '/finish-source-only.proj/d' build.proj
sed -i 's/Include="sdk" Condition/Include="runtime" Condition/' repo-projects/dotnet.proj

finish_component() {
    grep -F 'Building runtime...done' repositories.log
    mkdir -p result/runtime/artifacts/obj result/runtime/prereqs/packages
    mv artifacts/packages result/runtime/artifacts/
    if test -d artifacts/assets; then mv artifacts/assets result/runtime/artifacts/; fi
    mv artifacts/obj/manifests result/runtime/artifacts/obj/
    mv prereqs/packages/reference result/runtime/prereqs/packages/
}
