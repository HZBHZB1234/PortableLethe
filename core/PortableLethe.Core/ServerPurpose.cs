namespace PortableLethe.Core;

/// Why the framework is starting the local server.
///
/// The server cannot tell from its own environment: both the game launch (`Boot`) and the save
/// editor's standalone host window (`PortableLethe.Host`) start it the same way. The difference
/// matters for work that is only useful when a game is about to ask for something - the Addressables
/// catalogs and patch manifests are warmed at startup for a game launch, and skipped for a
/// dashboard-only session where nothing will request them.
///
/// It travels to the server as `PORTABLELETHE_SERVER_PURPOSE`; absent means <see cref="Game"/>, so a
/// bare `dotnet run`, the tests and an older launcher keep the previous behaviour.
public enum ServerPurpose
{
    /// The private-server launch: the game is about to boot and will ask for assets.
    Game = 0,

    /// The save editor's host window: only `/dashboard/*` and `/portablelethe/*` human traffic.
    Dashboard = 1,
}

public static class ServerPurposeText
{
    public const string EnvVar = "PORTABLELETHE_SERVER_PURPOSE";

    public static string ToWire(this ServerPurpose purpose) =>
        purpose == ServerPurpose.Dashboard ? "dashboard" : "game";
}
