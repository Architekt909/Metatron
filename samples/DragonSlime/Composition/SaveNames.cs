using System.Globalization;

namespace DragonSlime.Composition;

/*
  SaveNames: the numbered saves beside a root save. For a root "dragonslime.db", save n is "dragonslime-<n>.db" in the
  same folder, numbered from FirstNumber. A name is taken while its database, -wal or -shm file, or a folder at one of
  those paths, exists. ClaimNext claims the first free name by creating its file with FileMode.CreateNew, which the file
  system grants to one caller only, so two claims never get the same name.
*/
internal static class SaveNames
{
    // The number of the first save beside the root.
    internal const int FirstNumber = 2;

    // Save n beside rootPath: "<stem>-<n><ext>" in rootPath's folder, as a full path.
    internal static string NameFor(string rootPath, int n)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        var full = Path.GetFullPath(rootPath);
        var name = string.Create(
            CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(full)}-{n}{Path.GetExtension(full)}");
        return Path.Combine(Path.GetDirectoryName(full) ?? ".", name);
    }

    // True while save n's database, -wal or -shm path holds a file or a folder.
    internal static bool NameIsTaken(string rootPath, int n) =>
        StoreComposition.FilesOf(NameFor(rootPath, n)).Any(Path.Exists);

    // The number of the first save beside rootPath whose name is free now, from FirstNumber up.
    internal static int FirstFree(string rootPath)
    {
        var n = FirstNumber;
        while (NameIsTaken(rootPath, n))
            n++;
        return n;
    }

    // Claims the first save beside rootPath whose name is free, from FirstNumber up, and returns its full path: an empty
    // file that this call created. A create that fails because the name became taken moves to the next number; any
    // other failure (a name too long, a folder that refuses writes) goes to the caller. The number moves only past a
    // name that exists, so the loop ends within the folder's entry count plus one.
    internal static string ClaimNext(string rootPath)
    {
        for (var n = FirstNumber; ; n++)
        {
            if (NameIsTaken(rootPath, n))
                continue;

            var path = NameFor(rootPath, n);
            try
            {
                // CreateNew fails if the file exists, so this caller alone holds the name.
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }

                return path;
            }
            catch (IOException) when (NameIsTaken(rootPath, n))
            {
                // Another claim created it first; try the next number.
            }
        }
    }

    // The save beside rootPath with the highest number, as a full path, or null when there is none. It reads the folder's
    // file names and keeps those NameFor makes (the root's stem, "-", the number in plain digits, the root's extension).
    internal static string? Newest(string rootPath)
    {
        var root = Path.GetFullPath(rootPath);
        var prefix = Path.GetFileNameWithoutExtension(root) + "-";
        var extension = Path.GetExtension(root);
        var highest = 0;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(root) ?? "."))
        {
            var name = Path.GetFileName(file);
            if (name.Length <= prefix.Length + extension.Length
                || !name.StartsWith(prefix, StringComparison.Ordinal)
                || !name.EndsWith(extension, StringComparison.Ordinal))
            {
                continue;
            }

            var digits = name[prefix.Length..^extension.Length];
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n >= FirstNumber
                && n > highest
                && string.Equals(Path.GetFileName(NameFor(root, n)), name, StringComparison.Ordinal))
            {
                highest = n;
            }
        }

        return highest == 0 ? null : NameFor(root, highest);
    }
}
