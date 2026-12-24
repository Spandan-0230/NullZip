namespace NullZip.Core.Engine;

public static class SafePath
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Concat(['<', '>', ':', '"', '|', '?', '*'])
        .Distinct()
        .ToArray();

    public static string Resolve(string rootDirectory, string entryKey)
    {
        if (string.IsNullOrWhiteSpace(entryKey))
        {
            throw new InvalidDataException("The archive contains an entry with an empty name.");
        }

        var root = Path.GetFullPath(rootDirectory);
        if (!root.EndsWith(Path.DirectorySeparatorChar))
        {
            root += Path.DirectorySeparatorChar;
        }

        var normalized = entryKey.Replace('\\', '/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safeParts = new List<string>(parts.Length);

        foreach (var rawPart in parts)
        {
            if (rawPart == ".")
            {
                continue;
            }

            if (rawPart == "..")
            {
                throw new InvalidDataException($"Unsafe archive path blocked: {entryKey}");
            }

            var part = SanitizeSegment(rawPart);
            if (part.Length == 0 || part == "." || part == "..")
            {
                continue;
            }

            safeParts.Add(part);
        }

        if (safeParts.Count == 0)
        {
            throw new InvalidDataException($"Unsafe archive path blocked: {entryKey}");
        }

        var combined = Path.GetFullPath(Path.Combine([root, .. safeParts]));
        if (!combined.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsafe archive path blocked: {entryKey}");
        }

        return combined;
    }

    private static string SanitizeSegment(string segment)
    {
        var chars = segment.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(InvalidChars, chars[i]) >= 0 || char.IsControl(chars[i]))
            {
                chars[i] = '_';
            }
        }

        var value = new string(chars).TrimEnd(' ', '.');
        if (value.Length == 0)
        {
            return "_";
        }

        var stem = value.Split('.')[0];
        if (ReservedNames.Contains(stem))
        {
            value = "_" + value;
        }

        return value;
    }
}
