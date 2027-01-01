using System.Text.RegularExpressions;
using Microsoft.Build.Construction;
using Microsoft.Build.Evaluation;

namespace RulesMSBuild.ProjectSync;

// Resolve authored probes once. Inspection discovers inputs, while group validation
// checks that every discovered path was declared by the owning group.
internal sealed record DocumentProbes(IReadOnlySet<string> Files, bool RequiresWholeGraph)
{
    internal static DocumentProbes Read(Project project, ProjectRootElement document, Func<string, string> relative)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const string staticCall = @"\$\(\s*\[";
        const string fileCall = staticCall + @"\s*(?:MSBuild\s*\]\s*::\s*Get(?:Path|DirectoryName)OfFileAbove|System\.IO\.(?:File|Directory))";
        const string probe = @"\bExists\s*\(|" + fileCall;
        const string argument = @"(?:[^()$]|\$\([\w.-]+\))+";
        const string above = @"\$\(\[MSBuild\]::GetPathOfFileAbove\((" + argument + @")\)\)";
        const string exists = @"\bExists\s*\((" + argument + @")\)";
        var xml = Regex.Replace(document.RawXml, "<!--.*?-->", "", RegexOptions.Singleline);
        var decoded = System.Net.WebUtility.HtmlDecode(xml);
        var requiresWholeGraph = Regex.Count(decoded, staticCall, options) != Regex.Count(decoded, fileCall, options) ||
            document.Imports.Any(import => HasWildcard(project.ExpandString(BindFile(import.Project)))) ||
            document.Items.Any(item => item.ItemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase) &&
                HasWildcard(project.ExpandString(BindFile(item.Include))));
        var remaining = Regex.Count(decoded, probe, options);
        if (remaining == 0)
        {
            return new(files, requiresWholeGraph);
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
        return new(files, requiresWholeGraph);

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
            if (Regex.IsMatch(text, fileCall, options))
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

        string BindFile(string expression)
        {
            // ExpandString runs outside the import stack. Bind file-scoped properties to the authored document.
            return Regex.Replace(expression, @"\$\((MSBuildThisFile\w*)\)", match =>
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
        }

        string Expand(string expression)
        {
            expression = BindFile(expression);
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
            if (source.Length == 0 || !File.Exists(file))
            {
                throw Unsupported(source);
            }
            // Split groups omit only the exact .cs suffix (see source_sets and PreparedSync).
            if (source.EndsWith(".cs", StringComparison.Ordinal))
            {
                throw new InvalidDataException("Split group builds omit dependency C# sources. Use a non-.cs probe file instead of " + source);
            }
            files.Add(source);
            return file;
        }

        InvalidDataException Unsupported(string? source = null) => new("Expected paths without filesystem probes unless Exists or GetPathOfFileAbove resolves to a file: " +
            relative(document.FullPath) +
            (string.IsNullOrEmpty(source) ? "" : " -> " + source));
    }

    private static bool HasWildcard(string path) => path.Contains('*') || path.Contains('?');
}
