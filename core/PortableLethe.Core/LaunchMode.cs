namespace PortableLethe.Core;

/// <summary>
/// Which stack this launch wants, decided by the native start page (before CoreCLR/BepInEx
/// exists) and handed over as <c>PORTABLELETH_LAUNCH_MODE</c>, set in the doorstop's
/// <c>bootstrap.c</c> right after the gate answers:
///
///   (unset) / "private" -> private server: the full pre-launch pipeline runs
///   "official"          -> official client + mods: BepInEx loads, but only from
///                          <c>PortableLethe\official\</c>, and no private-server work happens
///
/// "vanilla" never reaches managed code at all (the doorstop skips the bootstrap), so there is
/// no third value to handle here. Anything unknown is treated as private: that is what every
/// launch did before this variable existed, so an old launcher with a new core (or vice versa)
/// keeps its old behaviour instead of silently disabling the server.
/// </summary>
public static class LaunchMode
{
    public const string EnvVar = "PORTABLELETH_LAUNCH_MODE";
    public const string Official = "official";
    public const string Private = "private";

    /// <summary>Raw variable value ("" when unset) - kept for logging/diagnostics.</summary>
    public static string Raw =>
        Environment.GetEnvironmentVariable(EnvVar)?.Trim() ?? "";

    /// <summary>Official client with BepInEx, no private server.</summary>
    public static bool IsOfficial =>
        string.Equals(Raw, Official, StringComparison.OrdinalIgnoreCase);

    /// <summary>Private server launch: the default, and what an unrecognised value falls back to.</summary>
    public static bool IsPrivate => !IsOfficial;

    /// <summary>Value to print in logs: "official", "private", or the raw unrecognised value.</summary>
    public static string Describe => IsOfficial ? Official : Private;
}
