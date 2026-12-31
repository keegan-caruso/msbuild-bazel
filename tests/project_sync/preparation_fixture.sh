#!/usr/bin/env bash
# Shared graph for both preparation benchmarks. Callers consume the entries array.
prepare_projects() {
    local workspace=$1 size=$2 name dependency i
    case $size in ''|*[!0-9]*) echo 'Root counts must be positive integers' >&2; exit 2 ;; esac
    if ((size<1)); then echo 'Root counts must be positive integers' >&2; exit 2; fi
    mkdir "$workspace"
    entries=()
    for ((i=0; i<3+size; i++)); do
        if ((i<3)); then
            name=Shared$i
            dependency=Shared$((i+1))
        else
            name=Root$((i-3))
            dependency=Shared0
            entries+=("$name/$name.csproj")
        fi
        mkdir "$workspace/$name"
        {
            printf '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>'
            if ((i!=2)); then
                printf '<ItemGroup><ProjectReference Include="../%s/%s.csproj" /></ItemGroup>' "$dependency" "$dependency"
            fi
            printf '</Project>'
        } > "$workspace/$name/$name.csproj"
        printf 'public class %s { public int Value() => 1; }\n' "$name" > "$workspace/$name/Code.cs"
    done
}
