namespace RulesMSBuild;

// Both inventories reject child reparse points before yielding them.
// File-only callers validate output roots separately.
internal static class NoLinkTree
{
    internal static IEnumerable<(string Path, bool IsDirectory)> Entries(string root, string error, bool ordered = false) =>
        Walk(root, error, entries: true, ordered, checkRoot: true);

    internal static IEnumerable<string> Files(string root, string error) =>
        Walk(root, error, entries: false, ordered: false).Select(entry => entry.Path);

    private static IEnumerable<(string Path, bool IsDirectory)> Walk(string root, string error, bool entries, bool ordered, bool checkRoot = false)
    {
        if (checkRoot && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(error + root);
        }
        var children = Directory.EnumerateFileSystemEntries(root);
        foreach (var path in ordered ? children.Order(StringComparer.Ordinal) : children)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidDataException(error + path);
            }
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (entries)
                {
                    yield return (path, true);
                }
                foreach (var child in Walk(path, error, entries, ordered))
                {
                    yield return child;
                }
            }
            else
            {
                yield return (path, false);
            }
        }
    }
}
