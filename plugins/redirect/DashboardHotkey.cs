using System;
using System.Diagnostics;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace PortableLethe.Redirect;

/// <summary>
/// Ctrl+F8 opens the local save editor in the browser.
///
/// The panel is a page served by the local server, and that server only exists while the game
/// runs - so the game is exactly where this entry point belongs: alt-tab to the browser, edit
/// the save, come back, enter any coupon code to reload (the panel says so too). The launcher
/// offers the same panel without the game (settings -> 存档面板), which is what the host
/// process is for; both paths resolve the port the same way, so neither can name a stale one.
///
/// The hotkey lives in the framework's own plugin on purpose: it is already installed, updated
/// and uninstalled with the pack, and it already knows how to find the server.
/// </summary>
internal static class DashboardHotkey
{
    /// <summary>Read from launcher.json; an empty value disables the hotkey.</summary>
    private const string DefaultSpec = "ctrl+F8";

    public static void Install(BasePlugin plugin)
    {
        var spec = PluginConfig.DashboardHotkey;
        if (spec.Length == 0)
        {
            RedirectLog.Info("存档面板热键已禁用（launcher.json: DashboardHotkey 为空）");
            return;
        }

        if (!HotkeySpec.TryParse(spec, out var hotkey))
        {
            RedirectLog.Warning($"存档面板热键 \"{spec}\" 无法识别，已禁用（形如 ctrl+F8；支持 F1-F12 / A-Z / 0-9 与 ctrl/alt/shift）");
            return;
        }

        try
        {
            ClassInjector.RegisterTypeInIl2Cpp<DashboardHotkeyBehaviour>();
        }
        catch (Exception)
        {
            // BepInEx registers the type itself on the first AddComponent; a reload may also
            // have registered it already. Either way, the next call is what fails or works.
        }

        try
        {
            var behaviour = plugin.AddComponent<DashboardHotkeyBehaviour>();
            behaviour.Configure(hotkey);
            RedirectLog.Info($"按 {hotkey.Display} 打开存档面板: {DashboardHotkeyUrl()}");
        }
        catch (Exception ex)
        {
            // never fatal: the panel is still reachable from the launcher's settings dialog
            RedirectLog.Warning($"存档面板热键没能挂上: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The panel's address. The server's real port may differ from the configured one
    /// (FindFreePort), and the launcher publishes it for this process - serverinfos rewriting
    /// already relies on that, so the hotkey reads the same value instead of guessing.
    /// </summary>
    public static string DashboardHotkeyUrl() => "http://127.0.0.1:" + ServerPort.Resolve() + "/dashboard";

    /// <summary>Opens the URL with the default browser; logged so a silent failure is traceable.</summary>
    public static void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
            RedirectLog.Info($"打开存档面板: {url}");
        }
        catch (Exception ex)
        {
            RedirectLog.Warning($"Process.Start 打不开浏览器（{ex.GetType().Name}），改用 Application.OpenURL");
            try
            {
                Application.OpenURL(url);
            }
            catch (Exception inner)
            {
                RedirectLog.Warning($"Application.OpenURL 也失败了: {inner.Message}");
            }
        }
    }
}

/// <summary>
/// Per-frame key polling. Il2CppInterop injects this type into the il2cpp domain and Unity
/// drives Update() like any other component; BepInEx keeps the GameObject alive across scene
/// loads, which matters because the game changes scenes constantly.
/// </summary>
public sealed class DashboardHotkeyBehaviour : MonoBehaviour
{
    private KeyCode _key = KeyCode.F8;
    private bool _ctrl = true;
    private bool _alt;
    private bool _shift;
    private bool _broken;

    public void Configure(HotkeySpec spec)
    {
        _key = spec.Key;
        _ctrl = spec.Ctrl;
        _alt = spec.Alt;
        _shift = spec.Shift;
    }

    private void Update()
    {
        if (_broken) return;

        try
        {
            if (!Input.GetKeyDown(_key)) return;

            // the modifier state is compared, not required: Ctrl+F8 must not fire on plain F8
            if (_ctrl != HasControl()) return;
            if (_alt != HasAlt()) return;
            if (_shift != HasShift()) return;

            DashboardHotkey.Open(DashboardHotkey.DashboardHotkeyUrl());
        }
        catch (Exception ex)
        {
            // one bad frame must not turn into an exception per frame in the game's log
            _broken = true;
            RedirectLog.Warning($"存档面板热键已停用（{ex.GetType().Name}: {ex.Message}）");
        }
    }

    private static bool HasControl() =>
        Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);

    private static bool HasAlt() =>
        Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);

    private static bool HasShift() =>
        Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
}

/// <summary>
/// A parsed hotkey ("ctrl+F8"). Hand-rolled instead of <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/>
/// because the generated interop enum is not guaranteed to round-trip through reflection, and a
/// wrong key silently means "the hotkey never fires" - the least diagnosable outcome.
/// </summary>
public readonly struct HotkeySpec
{
    public HotkeySpec(KeyCode key, bool ctrl, bool alt, bool shift)
    {
        Key = key;
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
    }

    public KeyCode Key { get; }
    public bool Ctrl { get; }
    public bool Alt { get; }
    public bool Shift { get; }

    /// <summary>What the log says; built here so the parser and the message cannot disagree.</summary>
    public string Display
    {
        get
        {
            var text = "";
            if (Ctrl) text += "Ctrl+";
            if (Alt) text += "Alt+";
            if (Shift) text += "Shift+";
            return text + KeyName(Key);
        }
    }

    public static bool TryParse(string spec, out HotkeySpec result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var ctrl = false;
        var alt = false;
        var shift = false;
        KeyCode key = KeyCode.None;

        foreach (var raw in spec.Split('+'))
        {
            var part = raw.Trim();
            if (part.Length == 0) return false;

            if (part.Equals("ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (part.Equals("alt", StringComparison.OrdinalIgnoreCase)) alt = true;
            else if (part.Equals("shift", StringComparison.OrdinalIgnoreCase)) shift = true;
            else if (TryParseKey(part, out var parsed)) key = parsed;
            else return false;
        }

        if (key == KeyCode.None) return false;
        result = new HotkeySpec(key, ctrl, alt, shift);
        return true;
    }

    /// <summary>F1-F12, A-Z and 0-9: enough for a launcher hotkey, and ambiguous names are rejected.</summary>
    private static bool TryParseKey(string text, out KeyCode key)
    {
        key = KeyCode.None;

        /* F1-F9 are two characters, F10-F12 are three - the first version only handled the
         * three-character form, so the default "ctrl+F8" parsed as garbage and was disabled. */
        if ((text[0] is 'f' or 'F') && text.Length is 2 or 3)
        {
            var number = 0;
            for (var i = 1; i < text.Length; i++)
            {
                if (!char.IsDigit(text[i])) return false;
                number = number * 10 + (text[i] - '0');
            }

            if (number is >= 1 and <= 12)
            {
                key = (KeyCode)((int)KeyCode.F1 + (number - 1));
                return true;
            }

            return false;
        }

        if (text.Length != 1) return false;

        var c = char.ToUpperInvariant(text[0]);
        if (c is >= 'A' and <= 'Z')
        {
            key = (KeyCode)((int)KeyCode.A + (c - 'A'));
            return true;
        }

        if (c is >= '0' and <= '9')
        {
            key = (KeyCode)((int)KeyCode.Alpha0 + (c - '0'));
            return true;
        }

        return false;
    }

    private static string KeyName(KeyCode key)
    {
        var value = (int)key;
        if (value >= (int)KeyCode.F1 && value <= (int)KeyCode.F12)
            return "F" + (value - (int)KeyCode.F1 + 1);
        if (value >= (int)KeyCode.A && value <= (int)KeyCode.Z)
            return ((char)('A' + value - (int)KeyCode.A)).ToString();
        if (value >= (int)KeyCode.Alpha0 && value <= (int)KeyCode.Alpha9)
            return ((char)('0' + value - (int)KeyCode.Alpha0)).ToString();
        return key.ToString();
    }
}
