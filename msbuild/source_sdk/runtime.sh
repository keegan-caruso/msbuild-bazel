# Select the runtime closure using the VMR's own repository references.
disable_vmr_publish
select_vmr_entry runtime
pin_otel_sources

finish_component() {
    grep -F 'Building runtime...done' repositories.log
    mkdir -p result/runtime/artifacts/obj result/runtime/prereqs/packages
    mv artifacts/packages result/runtime/artifacts/
    if test -d artifacts/assets; then mv artifacts/assets result/runtime/artifacts/; fi
    mv artifacts/obj/manifests result/runtime/artifacts/obj/
    mv prereqs/packages/reference result/runtime/prereqs/packages/
}
