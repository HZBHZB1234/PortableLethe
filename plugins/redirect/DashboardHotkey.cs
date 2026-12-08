using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
    private const string DefaultSpec = "ctrl+9";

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
            // Distinct from the "registered" line on purpose: this one only appears when the
            // hotkey actually fired, which is what a smoke test (and a bug report) greps for.
            RedirectLog.Info($"热键触发：打开存档面板 {url}");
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
///
/// Key state comes from <c>UnityEngine.Input</c>, which is what every hotkey-carrying mod in this
/// install uses (Lethe, LimbusPacketDump, RPGHelper: GetKeyDown/GetKey inside an injected
/// MonoBehaviour's Update), so it is the one mechanism known to work with real keyboards here.
/// Unity clears the key state when the game loses focus, so no extra window check is needed;
/// Win32 <c>GetAsyncKeyState</c> is only the fallback for a build whose input backend refuses the
/// legacy API (Unity throws InvalidOperationException when only the new Input System is enabled).
/// </summary>
public sealed class DashboardHotkeyBehaviour : MonoBehaviour
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);



    private KeyCode _key = KeyCode.Alpha9;
    private bool _ctrl = true;
    private bool _alt;
    private bool _shift;
    private bool _broken;
    private bool _started;
    private bool _wasDown;

    public void Configure(HotkeySpec spec)
    {
        _key = spec.Key;
        _ctrl = spec.Ctrl;
        _alt = spec.Alt;
        _shift = spec.Shift;
    }

    /// <summary>
    /// Must stay <c>public</c>: Il2CppInterop registers methods for Unity to call by name, and a
    /// private Update is simply never invoked - the first version was private and the hotkey was
    /// dead without a single log line saying so.
    /// </summary>
    public void Update()
    {
        if (!_started)
        {
            // once, so a future report can tell "not ticking" from "not detecting the key"
            _started = true;
            RedirectLog.Info("存档面板热键监听已启动");
        }

        if (_broken) return;

        try
        {
            // Unity stops reporting keys while the game is in the background, but an explicit
            // check also stops a held key from counting as a press when the player alt-tabs back.
            if (!Application.isFocused)
            {
                _wasDown = false;
                return;
            }

            var down = Down(_key);
            var pressed = down && !_wasDown;
            _wasDown = down;
            if (!pressed) return;

            /* Logged only when the configured key is actually pressed (one line per press), so a
             * "the hotkey does nothing" report can be split into "the key was never seen" and
             * "the modifier state did not match" without instrumenting anything again. */
            var ctrl = Held(KeyCode.LeftControl) || Held(KeyCode.RightControl);
            var alt = Held(KeyCode.LeftAlt) || Held(KeyCode.RightAlt);
            var shift = Held(KeyCode.LeftShift) || Held(KeyCode.RightShift);
            if (_ctrl != ctrl || _alt != alt || _shift != shift)
            {
                RedirectLog.Info($"{_key} 已按下，但修饰键不符：需要 Ctrl={_ctrl}/Alt={_alt}/Shift={_shift}，" +
                                 $"当前 Ctrl={ctrl}/Alt={alt}/Shift={shift}");
                return;
            }

            DashboardHotkey.Open(DashboardHotkey.DashboardHotkeyUrl());
        }
        catch (Exception ex)
        {
            // one bad frame must not turn into an exception per frame in the game's log
            _broken = true;
            RedirectLog.Warning($"存档面板热键已停用（{ex.GetType().Name}: {ex.Message}）");
        }
    }

    /// <summary>
    /// Key currently held, from Unity's input - the same call every hotkey-carrying mod in this
    /// install uses. A build that only enables the new Input System throws here; that is the one
    /// case where the OS state is read instead, so the hotkey keeps working either way.
    /// </summary>
    private static bool Held(KeyCode key)
    {
        try
        {
            return Input.GetKey(key);
        }
        catch (Exception)
        {
            return AsyncHeld(key);
        }
    }

    private static bool Down(KeyCode key) => Held(key);

    /// <summary>Fallback: the keyboard state of the whole desktop, via Win32.</summary>
    private static bool AsyncHeld(KeyCode key)
    {
        var vk = VirtualKeyOf(key);
        return vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>KeyCode -> Win32 virtual-key code, for exactly the keys HotkeySpec accepts.</summary>
    private static int VirtualKeyOf(KeyCode key)
    {
        var value = (int)key;
        if (value >= (int)KeyCode.F1 && value <= (int)KeyCode.F12)
            return 0x70 + (value - (int)KeyCode.F1);
        if (value >= (int)KeyCode.A && value <= (int)KeyCode.Z)
            return 'A' + (value - (int)KeyCode.A);
        if (value >= (int)KeyCode.Alpha0 && value <= (int)KeyCode.Alpha9)
            return '0' + (value - (int)KeyCode.Alpha0);
        return 0;
    }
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
