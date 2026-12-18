# jq -en --slurpfile seed seed.json --slurpfile recovery recovery.json -f verify-recovery.jq
def sdk:
    map(select(.mnemonic == "SourceSdkBuild" or .mnemonic == "SourceSdkAssemble"))
    | if length == 1 then .[0] else error("expected one SDK product action") end
    | if .exitCode == 0 and .status == "" then . else error("failed SDK build") end;

# Compare the complete declared product, including the installer mode manifest.
# Diagnostic logs contain timings and are intentionally outside the layout.
def layout:
    [.actualOutputs[]
        | select(.path | endswith("/product.generated/result.tar") | not)
        | if (.path | test("/product/|/product[.]generated/sdk[.]modes$"))
             and .digest.hashFunctionName == "SHA-256"
             and (.digest.hash | test("^[a-f0-9]{64}$"))
             and (.digest.sizeBytes | tonumber) >= 0
          then {path, sha256: .digest.hash, bytes: (.digest.sizeBytes | tonumber)}
          else error("invalid SDK output " + .path) end]
    | sort_by(.path)
    | if (any(.path | endswith("/product/dotnet")))
         and (any(.path | endswith("/product/sdk/11.0.100/MSBuild.dll")))
         and (any(.path | endswith("/product.generated/sdk.modes")))
         and (length == (unique_by(.path) | length))
      then . else error("incomplete or duplicate SDK output") end;

($seed | sdk) as $built
| ($recovery | sdk) as $hit
| if $built.runner != "local" or $built.cacheHit != false then error("expected a local seed build")
  elif $hit.runner != "remote cache hit" or $hit.cacheHit != true then error("expected a remote SDK hit")
  elif ($built | layout) != ($hit | layout) then error("SDK layouts differ")
  else $hit | layout | {outputs: length, bytes: (map(.bytes) | add)} end
