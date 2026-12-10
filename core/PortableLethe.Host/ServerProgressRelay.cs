namespace PortableLethe.Host;

/// Relays the server's own startup progress into the window's status file.
///
/// The dashboard window (doorstop/src/windows/limbus_dashboard.c) reads exactly one file,
/// <c>PortableLethe\state\dashboard-host.txt</c>, and this host owns it. The server cannot write
/// it - two writers, and the host owns the state machine - so the server publishes stage CODES
/// to <c>state\server-startup.txt</c> instead (see OpenLethe.Server.StartupProgress) and this
/// relay copies them across while the process boots.
///
/// Why it is worth a thread: on the first launch after a game patch the server rewrites every
/// static table before Kestrel binds, which is 30-90 s during which /health is silent. With one
/// frozen sentence on screen the user reads that as a hang and closes the window - which kills
/// the unpack and makes the next attempt start over. A moving stage (and the window's elapsed
/// counter) is what tells "working" and "hung" apart.
///
/// Contract with the pipeline, which matters more than the feature:
///  - only the *starting* phase is touched; the relay never invents a state word of its own;
///  - <see cref="Start"/> deletes a file left behind by a crashed run, so a stale "static-data"
///    can never be shown for a server that is not unpacking anything;
///  - the publish callback runs under the same gate <see cref="Stop"/> takes, so once Stop
///    returns, no relay write can still land behind the ready/error status that follows.
internal sealed class ServerProgressRelay
{
    private const int PollMs = 250;
    private const string FileName = "server-startup.txt";

    /// <summary>What the window says when the server reports nothing: it is simply starting.</summary>
    private const string DefaultStage = "server";

    private readonly string _path;
    private readonly Action<string, string> _publish;
    private readonly object _gate = new();
    private readonly Thread _thread;

    private bool _stopped;

    private ServerProgressRelay(string stateDir, Action<string, string> publish)
    {
        _path = Path.Combine(stateDir, FileName);
        _publish = publish;

        try { File.Delete(_path); } catch { /* a stale file only costs one wrong sentence */ }

        _thread = new Thread(Loop) { IsBackground = true, Name = "server-progress" };
        _thread.Start();
    }

    /// <summary>Starts relaying. <paramref name="publish"/> receives (stage, detail).</summary>
    public static ServerProgressRelay Start(string stateDir, Action<string, string> publish) =>
        new(stateDir, publish);

    public void Dispose() => Stop();

    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
        }

        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Loop()
    {
        var last = "";

        while (true)
        {
            lock (_gate)
            {
                if (_stopped) return;

                var (stage, detail) = Read();
                var key = stage + "\u0001" + detail;
                if (key != last)
                {
                    last = key;
                    _publish(stage, detail);
                }
            }

            Thread.Sleep(PollMs);
        }
    }

    /// <summary>
    /// The server's current phase: ("static-data", ...) while the unpack runs, ("server", "")
    /// before it and after it, or when the file is missing entirely.
    /// </summary>
    private (string stage, string detail) Read()
    {
        string text;
        try
        {
            text = File.ReadAllText(_path);
        }
        catch
        {
            return (DefaultStage, "");
        }

        var stage = "";
        var detail = "";

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("stage=", StringComparison.Ordinal)) stage = line["stage=".Length..].Trim();
            else if (line.StartsWith("detail=", StringComparison.Ordinal)) detail = line["detail=".Length..].Trim();
        }

        return (string.IsNullOrEmpty(stage) ? DefaultStage : stage, detail);
    }
}
