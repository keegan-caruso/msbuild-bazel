# jq -en --slurpfile seed seed.json --slurpfile recovery recovery.json -f verify-recovery.jq
def single($what):
    if length == 1 then .[0] else error("expected one " + $what) end;

def sdk:
    map(select(.mnemonic == "SourceSdkBuild")) | single("SourceSdkBuild")
    | if .exitCode == 0 and .status == "" then . else error("failed SDK build") end;

def archive:
    [.actualOutputs[] | select(.path | endswith("/sdk.tar.gz")) | .digest]
    | single("SDK archive")
    | if .hashFunctionName == "SHA-256" and (.hash | test("^[a-f0-9]{64}$")) and (.sizeBytes | tonumber) > 0
      then {sha256: .hash, bytes: (.sizeBytes | tonumber)}
      else error("invalid SDK archive digest") end;

($seed | sdk) as $built
| ($recovery | sdk) as $hit
| if $built.runner != "local" or $built.cacheHit != false then error("expected a local seed build")
  elif $hit.runner != "remote cache hit" or $hit.cacheHit != true then error("expected a remote SDK hit")
  elif ($built | archive) != ($hit | archive) then error("SDK archives differ")
  else $hit | archive end
