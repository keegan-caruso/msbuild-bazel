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
         and (any(.path | endswith("/product/sdk/11.0.101/MSBuild.dll")))
         and (any(.path | endswith("/product.generated/sdk.modes")))
         and (length == (unique_by(.path) | length))
      then . else error("incomplete or duplicate SDK output") end;

# Request --arg components required for a cold consumer. A warm consumer
# may have no intermediate spawns and cannot prove those stages were recovered.
def component($name; $runner; $cached):
    map(select(.mnemonic == $name))
    | if length == 1 then .[0] else error("expected exactly one " + $name) end
    | if .runner != $runner or .cacheHit != $cached or .exitCode != 0 or .status != ""
         or ((.digest.hash // "") | test("^[a-f0-9]{64}$") | not)
      then error("unexpected execution for " + $name) else . end
    | [.actualOutputs[]
        | if (.path | contains("/product.stages/"))
             and .digest.hashFunctionName == "SHA-256" and (.digest.hash | test("^[a-f0-9]{64}$"))
             and (.digest.sizeBytes | tonumber) >= 0
          then {path, sha256: .digest.hash, bytes: (.digest.sizeBytes | tonumber)}
          else error("invalid component output") end] as $files
    | if ($files | length) < 2 or ($files | length) != ($files | unique_by(.path) | length)
      then error("incomplete component outputs") else {key: .digest.hash, files: ($files | sort_by(.path))} end;

def stages($cache):
    ["SourceSdkComponentRuntime", "SourceSdkComponentCompiler", "SourceSdkComponentAspnetcore"] as $required
    | ([$seed[], $recovery[]] | map(.mnemonic | select(startswith("SourceSdkComponent"))) | unique) as $found
    | if ($required - $found | length) != 0 then error("missing component stages") else . end
    | [$found[] as $name
       | ($seed | component($name; "linux-sandbox"; false)) as $local
       | ($recovery | component($name; $cache + " cache hit"; true)) as $hit
       | if $local != $hit then error($name + " cache mismatch")
         else {name: $name, outputs: ($hit.files | length), bytes: ($hit.files | map(.bytes) | add)} end];

# The default check requires a remote cache. A copied disk cache is a
# separate experiment and must be requested explicitly with --arg cache disk.
($ARGS.named.cache // "remote") as $cache
| if ($cache != "disk" and $cache != "remote") then error("unsupported cache") else . end
| ($seed | sdk) as $built
| ($recovery | sdk) as $hit
| if $built.runner != "linux-sandbox" or $built.cacheHit != false then error("expected a linux-sandbox seed build")
  elif $hit.runner != ($cache + " cache hit") or $hit.cacheHit != true then error("expected a " + $cache + " SDK hit")
  elif $built.mnemonic != $hit.mnemonic or ($built.digest.hash | length) != 64 or $built.digest.hash != $hit.digest.hash then error("SDK actions differ")
  elif ($built | layout) != ($hit | layout) then error("SDK layouts differ")
  else $hit | layout | {outputs: length, bytes: (map(.bytes) | add)} end
| if $ARGS.named.components == "required" then . + {components: stages($cache)}
  elif $ARGS.named.components then error("use --arg components required")
  else . end
