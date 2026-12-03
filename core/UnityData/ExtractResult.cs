namespace LimbusPrivate.UnityData;

/// <summary>Result of a TextAsset extraction run.</summary>
public sealed class ExtractResult
{
    /// <summary>Number of TextAsset payloads written as files.</summary>
    public int FilesWritten { get; init; }

    /// <summary>
    /// Absolute output root that received the files: tables are written to
    /// <c>&lt;OutputDir&gt;\StaticData\static-data</c> and localize tables (when present in the
    /// bundle) to <c>&lt;OutputDir&gt;\Localize\en</c>.
    /// </summary>
    public string OutputDir { get; init; } = "";

    /// <summary>Absolute path of the bundle that was read.</summary>
    public string BundlePath { get; init; } = "";

    /// <summary>Lower-case hex SHA-256 of the bundle file (stable identity of the source data).</summary>
    public string BundleSha256 { get; init; } = "";
}
