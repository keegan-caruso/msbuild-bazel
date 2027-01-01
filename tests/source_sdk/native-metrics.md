# Compare native edit loops

Use a fresh source SDK consumer on Debian 13 for each case. Compare runs of
the same revision, RID, toolchain, baseline installer and edit. Record the
worker hosts, CPU and memory limits, cache state and job limit with the results.

* For System.Native, run the [runtime view probe](native-objects.md#check-selective-reruns-and-cache-recovery)
  through recovery. Use a separate empty action cache and content store for
  each cold case. For a warm-content comparison, repeat with the same content
  store and a fresh action cache. Stop the workers before recovery.
* For JIT or CoreCLR, run the object probe through revert. Keep the independent
  CMake reference checks. Their build times are excluded from the edit loop.

For a remote seed with a verified installer at `//:baseline`, include the
baseline files in the first download. With top-level downloads alone, Bazel
can repeat SDK extraction on an unchanged build. This option costs a full
baseline download and applies only during the seed. Use the same download
policy for both cases. The no-op must still execute zero actions.

```sh
probe=../../tests/source_sdk/qualify_runtime_views.py
python3 "$probe" seed dotnet --layout //:baseline --cache "$cache" \
  --executor "$executor" --remote-download-regex '.*/baseline/.*'
# Stop workers and disable cache writes before recovery.
python3 "$probe" recover dotnet --cache "$cache"
```

From the rules repository, supply a label, configured remote worker count and
evidence directory for each case. Use zero for sandbox execution. Keep the job
limit high enough to use the workers. A pair of workers sharing a machine
measures concurrency on that host only.

```sh
python3 tests/source_sdk/native_metrics.py \
  --case cold-1 1 "$first/native_probe/evidence" \
  --case cold-2 2 "$second/native_probe/evidence"
python3 tests/source_sdk/native_metrics.py --case local 0 "$third/jit_probe/evidence"
```

Compare wall time and critical path per phase. The clean phase starts after
source preparation. The no-op includes Bazel startup and analysis. The report
checks matching product digests and action counts across clean and edited
cases. Only compare runs whose probes passed. The report cannot verify the
cache's initial contents or prove server-side write protection.

The execution log counts spawns, including test XML helpers. Build events
count test labels and report which reused results. A locally reused action
can be absent from the execution log. Check the clean managed compilation
and its absence on edit. Executor IDs can change per container and do not
identify physical hosts. Network counters, when available, cover the whole
client host. Use isolated proxy or server counters for actual transfer volume.
