using System.Formats.Tar;

namespace CCCageWSL.Host;

internal static class ProjectArchive
{
    public const int MaxBytes = 32 * 1024 * 1024;
    private const int MaxEntries = 4096;
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void CheckProjectId(string id)
    {
        if (id.Length is < 1 or > 63 || id[0] == '-'
            || id.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
        {
            throw new ArgumentException("Use an explicit project ID of 1 to 63 lowercase letters, digits or hyphens, starting with a letter or digit.");
        }
    }

    public static byte[] Normalize(Stream source)
    {
        if (source.Length is < 1024 or > MaxBytes || source.Length % 512 != 0)
        {
            throw new InvalidDataException("The project archive must be an uncompressed tar of at most 32 MiB.");
        }
        source.Seek(-1024, SeekOrigin.End);
        Span<byte> end = stackalloc byte[1024];
        source.ReadExactly(end);
        if (end.ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("The project tar is missing its end of archive.");
        }
        source.Position = 0;

        using var result = new MemoryStream();
        using var reader = new TarReader(source, leaveOpen: true);
        var entries = new Dictionary<string, bool>(StringComparer.Ordinal);
        int count = 0;
        using (var writer = new TarWriter(result, leaveOpen: true))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                bool directory = entry.EntryType == TarEntryType.Directory;
                if (++count > MaxEntries
                    || (!directory && entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    || entry.Length > MaxBytes || (directory && entry.Length != 0))
                {
                    throw new InvalidDataException("The project tar must contain at most 4096 ordinary files and directories.");
                }

                string name = RelativeName(entry.Name, directory);
                if (!entries.TryAdd(name, directory))
                {
                    throw new InvalidDataException("The project tar repeats a path.");
                }
                if (name.Length == 0)
                {
                    continue; // The project directory is supplied by the explicitly selected ID.
                }

                var normalized = new UstarTarEntry(directory ? TarEntryType.Directory : TarEntryType.RegularFile, name)
                {
                    Mode = OwnerReadWrite | (directory ? UnixFileMode.UserExecute : entry.Mode & UnixFileMode.UserExecute),
                    ModificationTime = entry.ModificationTime
                };
                if (!directory)
                {
                    normalized.DataStream = entry.DataStream;
                }
                writer.WriteEntry(normalized);
                if (result.Length > MaxBytes - 1024)
                {
                    throw new InvalidDataException("The normalized project tar exceeds 32 MiB.");
                }
            }
            Span<byte> padding = stackalloc byte[4096];
            int read;
            while ((read = source.Read(padding)) != 0)
            {
                if (padding[..read].ContainsAnyExcept((byte)0))
                {
                    throw new InvalidDataException("The project tar contains data after its end of archive.");
                }
            }
            if (result.Length == 0)
            {
                // Keep an empty project export a valid, nonempty tar stream.
                writer.WriteEntry(new UstarTarEntry(TarEntryType.Directory, ".")
                {
                    Mode = OwnerReadWrite | UnixFileMode.UserExecute,
                    ModificationTime = DateTimeOffset.UnixEpoch
                });
            }
        }

        foreach (string name in entries.Keys)
        {
            for (int slash = name.LastIndexOf('/'); slash >= 0; slash = name.LastIndexOf('/', slash - 1))
            {
                if (entries.TryGetValue(name[..slash], out bool parentIsDirectory) && !parentIsDirectory)
                {
                    throw new InvalidDataException("A project tar path has an ordinary file as its parent.");
                }
            }
        }
        return result.ToArray();
    }

    private static string RelativeName(string name, bool directory)
    {
        if (directory && name is "." or "./")
        {
            return string.Empty;
        }
        if (name.StartsWith("./", StringComparison.Ordinal))
        {
            name = name[2..];
        }
        if (directory && name.EndsWith('/'))
        {
            name = name[..^1];
        }
        if (name.Contains('\\') || name.Any(char.IsControl)
            || name.Split('/').Any(segment => segment is "" or "." or ".."))
        {
            throw new InvalidDataException("A project tar path leaves the project or has an invalid component.");
        }
        return name;
    }
}
