using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

internal sealed class ProjectGroupPlan
{
    private sealed record Plan(string Root, Dictionary<string, Group> Groups);
    private sealed record Product(string Framework, string Assembly, string Kind, string? Output = null);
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

    internal void ValidateProject(Project project, string path, ProjectRootElement[] documents, Func<string, string> relative, HashSet<string> definitions)
    {
        var owner = Owner(path);
        var group = plan.Groups[owner];
        foreach (var document in documents)
        {
            CollectProbes(project, document, relative, group.SourcePaths.Contains, definitions);
            if (HasWildcardReferences(project, document))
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

    internal static bool HasWildcardReferences(Project project, ProjectRootElement document) =>
        document.Imports.Any(import => HasWildcard(project.ExpandString(import.Project))) ||
        document.Items.Any(item => item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) &&
            HasWildcard(project.ExpandString(item.Include)));

    // Keep successful probes even if they only affect a condition. Group
    // validation rejects all unmodeled static calls. Inspection also serves
    // whole graphs. Return true if property functions require that mode.
    internal static bool CollectProbes(Project project, ProjectRootElement document, Func<string, string> relative,
        Func<string, bool> allowed, ISet<string> definitions, bool inspection = false)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const string staticCall = @"\$\(\s*\[";
        const string fileCall = staticCall + @"\s*(?:MSBuild\s*\]\s*::\s*Get(?:Path|DirectoryName)OfFileAbove|System\.IO\.(?:File|Directory))";
        var probe = @"\bExists\s*\(|" + (inspection ? fileCall : staticCall);
        const string argument = @"(?:[^()$]|\$\([\w.-]+\))+";
        const string above = @"\$\(\[MSBuild\]::GetPathOfFileAbove\((" + argument + @")\)\)";
        const string exists = @"\bExists\s*\((" + argument + @")\)";
        var xml = Regex.Replace(document.RawXml, "<!--.*?-->", "", RegexOptions.Singleline);
        var decoded = System.Net.WebUtility.HtmlDecode(xml);
        var requiresWholeGraph = inspection && Regex.Count(decoded, staticCall, options) != Regex.Count(decoded, fileCall, options);
        var remaining = Regex.Count(decoded, probe, options);
        if (remaining == 0)
        {
            return requiresWholeGraph;
        }
        var preceding = new HashSet<ProjectPropertyElement>();
        foreach (var element in document.AllChildren)
        {
            Check(element, element.Condition);
            if (element is ProjectImportElement import)
            {
                Check(element, import.Project);
            }
            else if (element is ProjectPropertyElement property)
            {
                Check(element, property.Value);
                preceding.Add(property);
            }
            else if (element is ProjectItemElement item)
            {
                Check(element, item.Include);
            }
        }
        if (remaining != 0)
        {
            throw Unsupported();
        }
        return requiresWholeGraph;

        void Check(ProjectElement element, string? value)
        {
            if (string.IsNullOrEmpty(value) || !Regex.IsMatch(value, probe, options))
            {
                return;
            }
            var text = Regex.Replace(value, above, match =>
            {
                remaining--;
                var args = match.Groups[1].Value;
                if (!args.Contains(','))
                {
                    args += ", '$(MSBuildThisFileDirectory)'";
                }
                return RequireSource(Expand("$([MSBuild]::GetPathOfFileAbove(" + args + "))"));
            }, options);
            if (Regex.IsMatch(text, inspection ? fileCall : staticCall, options))
            {
                throw Unsupported();
            }
            foreach (Match match in Regex.Matches(text, exists, options))
            {
                remaining--;
                var file = Expand(match.Groups[1].Value.Trim().Trim('\'', '"'));
                // Import conditions are relative to the importing file. Other
                // conditions use the project directory, even in imported files.
                var directory = element is ProjectImportElement or ProjectImportGroupElement ? document.DirectoryPath : project.DirectoryPath;
                if (file.Length == 0 || HasWildcard(file))
                {
                    throw Unsupported();
                }
                RequireSource(Path.GetFullPath(file.Replace('\\', '/'), directory));
            }
        }

        string Expand(string expression)
        {
            // ExpandString runs outside the import stack. Bind file-scoped properties to the authored document.
            expression = Regex.Replace(expression, @"\$\((MSBuildThisFile\w*)\)", match =>
            {
                var directory = document.DirectoryPath + Path.DirectorySeparatorChar;
                return match.Groups[1].Value.ToUpperInvariant() switch
                {
                    "MSBUILDTHISFILE" => Path.GetFileName(document.FullPath),
                    "MSBUILDTHISFILENAME" => Path.GetFileNameWithoutExtension(document.FullPath),
                    "MSBUILDTHISFILEEXTENSION" => Path.GetExtension(document.FullPath),
                    "MSBUILDTHISFILEFULLPATH" => document.FullPath,
                    "MSBUILDTHISFILEDIRECTORY" => directory,
                    "MSBUILDTHISFILEDIRECTORYNOROOT" => directory[Path.GetPathRoot(directory)!.Length..],
                    _ => throw Unsupported()
                };
            }, options);
            // ExpandString sees the final value. A reassigned property, or one
            // defined after the probe, cannot establish its evaluation-time path.
            foreach (Match match in Regex.Matches(expression, @"\$\(([\w.-]+)\)"))
            {
                var property = project.GetProperty(match.Groups[1].Value);
                if (property is null || !property.IsReservedProperty && !property.IsGlobalProperty &&
                    (property.Predecessor is not null || !preceding.Contains(property.Xml)))
                {
                    throw Unsupported();
                }
            }
            return project.ExpandString(expression);
        }

        string RequireSource(string file)
        {
            var source = file.Length != 0 ? relative(file) : "";
            if (!allowed(source) || !File.Exists(file))
            {
                throw Unsupported(source);
            }
            if (source.EndsWith(".cs", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Split group builds omit dependency C# sources. Use a non-.cs probe file instead of " + source);
            }
            definitions.Add(source);
            return file;
        }

        InvalidDataException Unsupported(string? source = null) => new("Scoped project groups require paths without filesystem probes " +
            "unless Exists or GetPathOfFileAbove resolves to a file in srcs or shared_srcs: " + relative(document.FullPath) +
            (string.IsNullOrEmpty(source) ? "" : " -> " + source));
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

            var directory = product.Output ?? path[..(path.LastIndexOf('/') + 1)] + $"bin/{options.Configuration}/{product.Framework}";
            var output = $"{directory}/{product.Assembly}";
            if (!GraphProjectKind.HasAssembly(project) ||
                project.GetPropertyValue("TargetFramework") != product.Framework ||
                project.GetPropertyValue("OutputType") != product.Kind ||
                evaluated.Relative(project.GetPropertyValue("TargetPath")) != output)
            {
                throw new InvalidDataException($"Project group output metadata differs from MSBuild for {path}; expected {product.Kind} at {output}. Declare custom output directories in output_paths.");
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
