using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RulesMSBuild.GraphBuild;

// Both partition and explicit Restore handoffs use the same portable path tokens.
internal sealed class RestorePaths(string root, string sdk)
{
    private const string Workspace = "__RULES_MSBUILD_WORKSPACE__";
    private const string Sdk = "__RULES_MSBUILD_SDK__";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static string Encode(string path, string source) => Path.GetExtension(source).ToLowerInvariant() switch
    {
        ".json" or ".metadata" or ".cache" => JsonEncodedText.Encode(path, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
        ".xml" or ".config" or ".props" or ".targets" => SecurityElement.Escape(path)!,
        _ => path,
    };

    internal void Capture(string source, string destination) => Transfer(source, destination, capture: true);

    internal void Apply(string source, string destination) => Transfer(source, destination, capture: false);

    private void Transfer(string source, string destination, bool capture)
    {
        // Preserve generated BOMs and opaque custom Restore outputs byte-for-byte.
        var bytes = File.ReadAllBytes(source);
        if (System.Text.Unicode.Utf8.IsValid(bytes) && !bytes.AsSpan().Contains((byte)0))
        {
            var text = Utf8.GetString(bytes);
            var workspace = Encode(root, source);
            var tools = Encode(sdk, source);
            if (capture)
            {
                if (text.Contains(Workspace, StringComparison.Ordinal) || text.Contains(Sdk, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Reserved restore placeholder in " + source);
                }
                text = tools.Length >= workspace.Length
                    ? text.Replace(tools, Sdk).Replace(workspace, Workspace)
                    : text.Replace(workspace, Workspace).Replace(tools, Sdk);
            }
            else
            {
                text = text.Replace(Workspace, workspace).Replace(Sdk, tools);
            }
            bytes = Utf8.GetBytes(text);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var stream = File.Open(destination, FileMode.CreateNew, FileAccess.Write);
        stream.Write(bytes);
    }
}
