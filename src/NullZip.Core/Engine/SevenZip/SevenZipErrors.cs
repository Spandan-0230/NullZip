namespace NullZip.Core.Engine.SevenZip;

/// <summary>The archive needs a password before its contents can be read.</summary>
public sealed class ArchivePasswordRequiredException : Exception
{
    public ArchivePasswordRequiredException(string message = "This archive is encrypted and needs a password.")
        : base(message)
    {
    }
}

/// <summary>A password was supplied for an encrypted 7z archive, but it did not unlock the data.</summary>
public sealed class ArchiveWrongPasswordException : Exception
{
    public ArchiveWrongPasswordException(string message = "Incorrect password or corrupt encrypted 7z data.", Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>
/// The archive is a valid 7z container but uses a coder or folder layout that the in-house
/// engine does not decode. The archive engine falls back to SharpCompress for these archives.
/// </summary>
internal sealed class SevenZipUnsupportedFeatureException : Exception
{
    public SevenZipUnsupportedFeatureException(string message) : base(message)
    {
    }
}
