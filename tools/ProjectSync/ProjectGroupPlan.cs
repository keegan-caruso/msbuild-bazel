using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

internal sealed class ProjectGroupPlan
{
    private sealed record Plan(string Root, Dictionary<string, Group> Groups);
    private sealed record Product(string Framework, string Assembly, string Kind);
    private sealed record Group(Dictionary<string, Product> Projects, string[] Sources, string[] Deps)
    {
        internal HashSet<string> SourcePaths { get; } = Sources.ToHashSet(StringComparer.Ordinal);
    }

    private readonly Plan plan;
    private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal);

    private ProjectGroupPlan(Plan plan, string[] entries, IReadOnlySet<string> sources)
    {
        this.plan = plan;
        if (!plan.Groups[plan.Root].Projects.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(entries) ||
            !sources.SetEquals(plan.Groups.Values.SelectMany(group => group.Sources)))
        {
            throw new InvalidDataException("Group declaration does not match the staged entries and sources: " + plan.Root);
        }
        foreach (var (label, group) in plan.Groups)
        {
            foreach (var path in group.Projects.Keys)
            {
                if (!owners.TryAdd(path, label))
                {
                    throw new InvalidDataException("Project has multiple group owners: " + path);
                }
            }
        }
    }

    internal static ProjectGroupPlan Read(string file, string[] entries, PreparedWorkspace prepared)
    {
        var plan = JsonSerializer.Deserialize<Plan>(File.ReadAllText(file), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }) ?? throw new InvalidDataException("Missing project group declaration");
        return new(plan, entries, prepared.Sources);
    }

    internal void ValidateProject(Project project, string path, ProjectRootElement[] documents, Func<string, string> relative)
    {
        var owner = Owner(path);
        var group = plan.Groups[owner];
        foreach (var document in documents)
        {
            // A lookup for an undeclared file could otherwise disappear in the
            // scoped view and conceal an import or project dependency. Strip XML
            // comments so prose does not trip the probe guards.
            var activeXml = Regex.Replace(document.RawXml, "<!--.*?-->", "", RegexOptions.Singleline);
            if (Regex.IsMatch(activeXml, @"\bExists\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                activeXml.Contains("$([", StringComparison.Ordinal) ||
                document.Imports.Any(import => HasWildcard(project.ExpandString(import.Project))) ||
                document.Items.Any(item => item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) &&
                    HasWildcard(project.ExpandString(item.Include))))
            {
                throw new InvalidDataException("Scoped project groups require explicit imports and ProjectReference paths without filesystem probes: " +
                    relative(document.FullPath));
            }
        }

        // Use evaluated items before ProjectGraph adds the SDK's transitive
        // edges. An imported or conditional direct edge still needs a group dep.
        foreach (var reference in project.GetItems("ProjectReference"))
        {
            var referencedPath = relative(reference.GetMetadataValue("FullPath"));
            if (!owners.TryGetValue(referencedPath, out var dependency) ||
                dependency != owner && !group.Deps.Contains(dependency, StringComparer.Ordinal))
            {
                throw new InvalidDataException($"Undeclared project group edge: {path} ({owner}) -> {referencedPath}; add its owning group to deps");
            }
        }
    }

    internal void ValidateGraph(EvaluatedGraph evaluated, SyncOptions options)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in evaluated.Graph.ProjectNodes)
        {
            var project = node.ProjectInstance;
            var path = evaluated.Relative(project.FullPath);
            var owner = Owner(path);
            var group = plan.Groups[owner];
            var product = group.Projects[path];
            if (!evaluated.IsStandardNetSdk(node))
            {
                throw new InvalidDataException("Project groups require a standard SDK C# project: " + path);
            }

            var expected = new Dictionary<string, string>(evaluated.EvaluationProperties, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in project.GlobalProperties)
            {
                if (name.Equals("IsGraphBuild", StringComparison.OrdinalIgnoreCase) && value == "true")
                {
                    continue;
                }
                if (!expected.Remove(name, out var original) || value != original)
                {
                    throw new InvalidDataException($"Project group edge changes global property {name} for {path}");
                }
            }
            if (expected.Count != 0)
            {
                throw new InvalidDataException($"Project group edge removes global properties from {path}: {string.Join(", ", expected.Keys.Order(StringComparer.Ordinal))}");
            }

            if (!seen.Add(path))
            {
                throw new InvalidDataException("Project groups require one standard SDK C# configuration per project: " + path);
            }

            var output = path[..(path.LastIndexOf('/') + 1)] + $"bin/{options.Configuration}/{product.Framework}/{product.Assembly}";
            if (!GraphProjectKind.HasAssembly(project) ||
                project.GetPropertyValue("TargetFramework") != product.Framework ||
                project.GetPropertyValue("OutputType") != product.Kind ||
                evaluated.Relative(project.GetPropertyValue("TargetPath")) != output)
            {
                throw new InvalidDataException($"Project group output metadata differs from MSBuild for {path}; expected {product.Kind} at {output}");
            }

            foreach (var input in evaluated.Inputs[evaluated.Key(node)])
            {
                if (!group.SourcePaths.Contains(input) && options.View?.Labels.ContainsKey(input) != true)
                {
                    throw new InvalidDataException($"Missing input in project group {owner} for {path}: {input}; add it to srcs or shared_srcs");
                }
            }
        }
    }

    private string Owner(string path) => owners.TryGetValue(path, out var owner) ? owner :
        throw new InvalidDataException("MSBuild evaluated a project outside its declared groups: " + path);

    private static bool HasWildcard(string path) => path.Contains('*') || path.Contains('?');
}
