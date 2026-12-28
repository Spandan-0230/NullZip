namespace NullZip.Core.Integration;

/// <summary>
/// Pure helpers for the optional "email when finished" flow: which files to attach for a
/// finished archive and how to build the fallback mailto draft.
/// </summary>
public static class EmailDraft
{
    /// <summary>
    /// Returns the archive and, for split outputs, every companion volume file in order.
    /// The first attachment is always the primary output the job reported or, for split
    /// archives, the first volume file.
    /// </summary>
    public static IReadOnlyList<string> ResolveAttachments(string? outputPath, bool splitVolumes)
    {
        var attachments = new List<string>();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return attachments;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(outputPath);
        }
        catch
        {
            return attachments;
        }

        if (File.Exists(fullPath))
        {
            attachments.Add(fullPath);
        }

        if (!splitVolumes)
        {
            return attachments;
        }

        string? volumeBase = null;
        if (fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // Multi-volume SFX outputs keep the stub as name.exe beside name.7z.001, .002…
            volumeBase = fullPath[..^4] + ".7z";
        }
        else if (fullPath.EndsWith(".001", StringComparison.OrdinalIgnoreCase))
        {
            volumeBase = fullPath[..^4];
        }
        else if (File.Exists(fullPath + ".001"))
        {
            // Some engine versions report the base name for a split archive.
            volumeBase = fullPath;
        }

        if (volumeBase is null)
        {
            return attachments;
        }

        for (var index = 1; index <= 99_999; index++)
        {
            var volumePath = volumeBase + "." + index.ToString("000");
            if (!File.Exists(volumePath))
            {
                break;
            }

            if (!attachments.Any(existing => string.Equals(existing, volumePath, StringComparison.OrdinalIgnoreCase)))
            {
                attachments.Add(volumePath);
            }
        }

        return attachments;
    }

    /// <summary>Builds the mailto URI used when Simple MAPI is unavailable.</summary>
    public static string BuildMailtoUri(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            return "mailto:";
        }

        return "mailto:?subject=" + Uri.EscapeDataString(subject);
    }
}
