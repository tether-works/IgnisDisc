namespace CdBurner.Cli;

/// <summary>
/// Replaces the disc folders of an earlier authoring run (<c>VIDEO_TS</c>, <c>BDMV</c>...) with new ones. The new disc is
/// authored in a folder beside them, so a failed run leaves the old disc as it was, and no old file ends up in the new one.
/// </summary>
internal sealed class AuthoredFolderReplacement : IDisposable
{
    private readonly string _output;
    private readonly string[] _folders;

    private AuthoredFolderReplacement(string output, string[] folders)
    {
        _output = output;
        _folders = folders;
        StagingFolder = Path.Combine(output, ".ignisdisc-new-" + Guid.NewGuid().ToString("N")[..8]);
    }

    /// <summary>Where to author the new disc.</summary>
    public string StagingFolder { get; }

    /// <summary>
    /// Starts a replacement, or returns null when none of <paramref name="folders"/> under <paramref name="output"/> has
    /// anything in it. Refuses inputs that lie inside a folder that would be replaced.
    /// </summary>
    public static AuthoredFolderReplacement? StartIfNeeded(string output, IReadOnlyList<string> inputs, params string[] folders)
    {
        output = Path.GetFullPath(output);
        var existing = folders.Select(f => Path.Combine(output, f))
            .Where(p => Directory.Exists(p) && Directory.EnumerateFileSystemEntries(p).Any())
            .ToList();
        if (existing.Count == 0)
        {
            return null;
        }

        foreach (string input in inputs.Select(Path.GetFullPath))
        {
            // An input folder that holds the old disc is as wrong as an input inside it.
            string? hit = existing.FirstOrDefault(e => IsSameOrInside(input, e) || IsSameOrInside(e, input));
            if (hit != null)
            {
                throw new CommandLineException($"The input '{input}' and the folder to be replaced, '{hit}', overlap. Choose another output folder.");
            }
        }
        return new AuthoredFolderReplacement(output, folders);
    }

    /// <summary>Puts the new folders in place of the old ones. Puts the old ones back if that fails.</summary>
    public void Commit()
    {
        var undo = new Stack<Action>();
        var old = new List<string>();
        try
        {
            foreach (string folder in _folders)
            {
                string target = Path.Combine(_output, folder);
                string aside = Path.Combine(_output, $"{folder}.{Path.GetFileName(StagingFolder)[^8..]}.old");
                if (Directory.Exists(target))
                {
                    Directory.Move(target, aside);
                    old.Add(aside);
                    undo.Push(() => Directory.Move(aside, target));
                }
                string made = Path.Combine(StagingFolder, folder);
                if (Directory.Exists(made))
                {
                    Directory.Move(made, target);
                    undo.Push(() => Directory.Move(target, made));
                }
            }
        }
        catch
        {
            while (undo.TryPop(out var step))
            {
                step();
            }
            throw;
        }

        foreach (string folder in old)
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(StagingFolder))
            {
                Directory.Delete(StagingFolder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left-over staging files do not change the result.
        }
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        string f = Path.TrimEndingDirectorySeparator(folder);
        string p = Path.TrimEndingDirectorySeparator(path);
        return p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
