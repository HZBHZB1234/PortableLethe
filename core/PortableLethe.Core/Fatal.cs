using System.Runtime.InteropServices;

namespace PortableLethe.Core;

/// <summary>
/// Stops the launch with something the player can actually read. Used when a requirement that
/// cannot be worked around later is missing (e.g. Lethe.dll on a private-server launch).
/// </summary>
public static class Fatal
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;

    /// <summary>Logs, shows a top-most message box, then ends the process.</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public static void Stop(string title, string message, int exitCode = 3)
    {
        Log.Error(message);

        /* A modal box is right for a player and wrong for anything automated: it blocks the
         * process forever with nobody to click it. tests/CI set this to keep the exit code. */
        var headless = Environment.GetEnvironmentVariable("PORTABLELETHE_NO_DIALOG") == "1"
                       || Environment.GetEnvironmentVariable("LIMBUS_NO_DIALOG") == "1";
        if (!headless)
        {
            try
            {
                MessageBox(IntPtr.Zero, message, title, MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
            }
            catch (Exception ex)
            {
                Log.Warn($"弹窗失败: {ex.Message}");
            }
        }

        Environment.Exit(exitCode);
    }
}
