namespace LimbusPrivate.UnityData;

/// <summary>Result of a TextAsset extraction run.</summary>
public sealed class ExtractResult
{
    /// <summary>Number of TextAsset payloads written as files.</summary>
    public int FilesWritten { get; init; }

    /// <summary>Absolute output directory that received the files.</summary>
    public string OutputDir { get; init; } = "";

    /// <summary>Absolute path of the bundle that was read.</summary>
    public string BundlePath { get; init; } = "";

    /// <summary>Lower-case hex SHA-256 of the bundle file (stable identity of the source data).</summary>
    public string BundleSha256 { get; init; } = "";
}
