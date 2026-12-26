#!/usr/bin/env dotnet
#:property PublishAot=false
#:include ../managed/PartitionProfile.cs
// Convert partition_benchmark.py reports into ProjectSync mapping weights.
if (args is not ([_] or [_, "--edits", _]))
    throw new ArgumentException("Usage: partition_profile.cs DIRECTORY [--edits FILE]");
Console.WriteLine(PartitionProfile.Calibrate(args[0], args.Length == 3 ? args[2] : null).ToJsonString());
