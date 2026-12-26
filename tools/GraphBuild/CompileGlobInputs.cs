using Microsoft.Build.Execution;

namespace RulesMSBuild.GraphBuild;

// Expand only the staged action workspace, after prepared Restore key verification.
// The serialized pattern contract stays stable when source membership changes.
internal static class CompileGlobInputs
{
    internal static GraphContract Expand(GraphContract contract, ContractFiles files)
    {
        var patterns = contract.Projects.Values.SelectMany(project => project.AllCompileGlobs())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (patterns.Length == 0)
        {
            return contract;
        }
        contract.RequireVersion(11, "Compile globs");
        var reservedAndOutputs = contract.SharedInputs.Concat((contract.DefinitionDigests ?? []).Keys)
            .Concat(contract.Restore?.Inputs ?? []).Concat(contract.Restore?.Outputs ?? [])
            .Concat(contract.Projects.Values.SelectMany(project => project.AllOutputFiles()))
            .ToArray();
        var directories = contract.Projects.Values.SelectMany(project => project.AllOutputDirectories())
            .Concat(contract.TemporaryDirectories ?? [])
            .ToArray();
        var members = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            var compiled = GraphSourcePattern.Compile(pattern);
            if (reservedAndOutputs.Any(compiled.Matches) || directories.Any(compiled.OverlapsDirectory))
            {
                throw new InvalidDataException("Compile glob overlaps definitions, Restore or owned outputs: " + pattern);
            }
            members.Add(pattern, Members(compiled, files));
        }
        string[] Inputs(string[] explicitInputs, string[]? globs) => explicitInputs.Concat((globs ?? [])
            .SelectMany(pattern => members[pattern])).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var projects = contract.Projects.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Inputs = Inputs(pair.Value.Inputs, pair.Value.CompileGlobs),
            Configurations = pair.Value.Configurations?.Select(configuration => configuration with
            {
                Inputs = Inputs(configuration.Inputs, configuration.CompileGlobs)
            }).ToArray()
        }, StringComparer.Ordinal);
        // Resolve new members now to reject links before hashing.
        files.ResolveInputs(members.Values.SelectMany(paths => paths));
        return contract with
        {
            Projects = projects
        };
    }

    internal static void VerifyUnchanged(GraphContract contract, ContractFiles files)
    {
        var projects = contract.Projects.Values;
        var patterns = projects.SelectMany(project => project.AllCompileGlobs()).Distinct(StringComparer.Ordinal).ToArray();
        if (patterns.Length == 0)
        {
            return;
        }
        var inputs = projects.SelectMany(project => project.AllInputs()).ToHashSet(StringComparer.Ordinal);
        foreach (var pattern in patterns)
        {
            var compiled = GraphSourcePattern.Compile(pattern);
            if (!Members(compiled, files).ToHashSet(StringComparer.Ordinal).SetEquals(inputs.Where(compiled.Matches)))
            {
                throw new InvalidDataException("Build modified Compile glob membership: " + pattern);
            }
        }
    }

    private static string[] Members(CompiledGraphSourcePattern compiled, ContractFiles files)
    {
        if (compiled.Directory.Length != 0)
        {
            files.Resolve(compiled.Directory);
        }
        return compiled.Members(files.Root);
    }

    internal static void Validate(ProjectInstance instance, ProjectContract contract, ContractFiles files)
    {
        if (contract.CompileGlobs is not { Length: > 0 } globs)
        {
            return;
        }
        var projectDir = Path.GetDirectoryName(instance.FullPath)!;
        string Relative(string path) => RelativePathComponents.LogicalRelative(files.Root, Path.GetFullPath(path.Replace('\\', '/'), projectDir));
        var compileItems = instance.GetItems("Compile").Select(item => Relative(item.EvaluatedInclude)).ToArray();
        var other = MSBuildPolicy.NonCompileItemKinds
            .SelectMany(instance.GetItems).Select(item => Relative(item.EvaluatedInclude)).ToArray();
        foreach (var pattern in globs)
        {
            var compiled = GraphSourcePattern.Compile(pattern);
            var actual = compileItems.Where(compiled.Matches).ToHashSet(StringComparer.Ordinal);
            var expected = contract.Inputs.Where(compiled.Matches).ToHashSet(StringComparer.Ordinal);
            if (!actual.SetEquals(expected) || other.Any(compiled.Matches))
            {
                throw new InvalidDataException("Compile glob no longer selects only Compile items; rerun sync: " + pattern);
            }
        }
    }
}
