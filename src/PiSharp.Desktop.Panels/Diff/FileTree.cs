// Decision 0019 (P7): the diff panel's changed-file tree. Folders come before files, both by name (ordinal, ignoring case); a folder with
// only one sub-folder and no files is shown as one "a/b" row, as editors show compact folders. Each folder adds up its files' counts.
namespace PiSharp.Desktop.Panels.Diff;

/// <summary>A folder or a file of the changed-file tree.</summary>
public sealed class FileTreeNode
{
    /// <summary>The row's text: a file name, or one or more folder names joined by '/'.</summary>
    public required string Name { get; init; }

    /// <summary>The full relative path ('/' separators).</summary>
    public required string Path { get; init; }

    /// <summary>The file, for a file row.</summary>
    public ChangedFile? File { get; init; }

    /// <summary>Whether this is a folder.</summary>
    public bool IsFolder => File is null;

    /// <summary>Sub-folders, then files.</summary>
    public List<FileTreeNode> Children { get; } = [];

    /// <summary>Added lines in this file or folder.</summary>
    public int Added => File?.Added ?? Children.Sum(child => child.Added);

    /// <summary>Removed lines in this file or folder.</summary>
    public int Removed => File?.Removed ?? Children.Sum(child => child.Removed);

    /// <summary>Every file under this node, in tree order.</summary>
    public IEnumerable<ChangedFile> Files() => File is { } file ? [file] : Children.SelectMany(child => child.Files());

    /// <summary>The tree's top rows for <paramref name="files"/>.</summary>
    public static IReadOnlyList<FileTreeNode> Build(IEnumerable<ChangedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var root = new Folder("");
        foreach (var file in files)
        {
            var parts = file.Path.Split('/');
            var folder = root;
            for (var index = 0; index < parts.Length - 1; index++)
            {
                if (!folder.Folders.TryGetValue(parts[index], out var next))
                    folder.Folders[parts[index]] = next = new Folder(string.Join('/', parts[..(index + 1)]));
                folder = next;
            }
            folder.Files.Add(file);
        }
        return Rows(root);
    }

    private static List<FileTreeNode> Rows(Folder folder)
    {
        var rows = new List<FileTreeNode>();
        foreach (var (name, child) in folder.Folders.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var label = name;
            var current = child;
            while (current.Files.Count == 0 && current.Folders.Count == 1)
            {
                var (nextName, next) = current.Folders.First();
                label += "/" + nextName;
                current = next;
            }
            var node = new FileTreeNode { Name = label, Path = current.Path };
            node.Children.AddRange(Rows(current));
            rows.Add(node);
        }
        foreach (var file in folder.Files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
            rows.Add(new FileTreeNode { Name = file.Name, Path = file.Path, File = file });
        return rows;
    }

    private sealed class Folder(string path)
    {
        public string Path { get; } = path;

        public Dictionary<string, Folder> Folders { get; } = new(StringComparer.Ordinal);

        public List<ChangedFile> Files { get; } = [];
    }
}
