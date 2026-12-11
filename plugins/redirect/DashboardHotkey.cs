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
/// "Is it down?" is answered by two sources, OR-ed together in <see cref="Held"/>:
///
/// * <c>UnityEngine.Input</c> - the call every hotkey-carrying mod in this install uses (Lethe,
///   LimbusPacketDump, RPGHelper: GetKeyDown/GetKey inside an injected MonoBehaviour's Update).
/// * the Win32 keyboard state - because Unity's input on Windows is fed by this window's own key
///   messages. A key that is already down when the window (re)gains focus has no WM_KEYDOWN left
///   to be learned from, and a modifier never auto-repeats, so the engine keeps reporting it up
///   until the player releases and presses it again. That is precisely this hotkey's situation:
///   it opens a browser tab, so focus leaves and comes back between two presses, and the first
///   single-mechanism version reported a physically held Ctrl as up ("当前 Ctrl=False").
///
/// The OR cannot invent a key that is not down - it can only stop the engine from hiding one -
/// and both answers are asked every frame, so this is not a fallback that silently takes over.
/// </summary>
public sealed class DashboardHotkeyBehaviour : MonoBehaviour
{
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
            /* Unity stops reporting keys while the game is in the background, and the OS state
             * read below is desktop-wide, so the window check stays. _wasDown deliberately keeps
             * its last focused value here: clearing it would let a key still held across an
             * alt-tab - or across the browser tab this hotkey just opened - count as a fresh
             * press the moment focus comes back. */
            if (!Application.isFocused) return;

            var down = Held(_key);
            var pressed = down && !_wasDown;
            _wasDown = down;
            if (!pressed) return;

            /* Logged only when the configured key is actually pressed (one line per press), so a
             * "the hotkey does nothing" report can be split into "the key was never seen" and
             * "the modifier state did not match" without instrumenting anything again. When the
             * two sources disagree the line also carries both readings: "the engine missed a held
             * Ctrl" and "Ctrl really was not down" are different bugs, and this line is the only
             * place that can tell them apart afterwards. */
            var engineCtrl = EngineHeld(KeyCode.LeftControl) || EngineHeld(KeyCode.RightControl);
            var engineAlt = EngineHeld(KeyCode.LeftAlt) || EngineHeld(KeyCode.RightAlt);
            var engineShift = EngineHeld(KeyCode.LeftShift) || EngineHeld(KeyCode.RightShift);
            var osCtrl = OsKeyboard.Held(KeyCode.LeftControl) || OsKeyboard.Held(KeyCode.RightControl);
            var osAlt = OsKeyboard.Held(KeyCode.LeftAlt) || OsKeyboard.Held(KeyCode.RightAlt);
            var osShift = OsKeyboard.Held(KeyCode.LeftShift) || OsKeyboard.Held(KeyCode.RightShift);
            var ctrl = engineCtrl || osCtrl;
            var alt = engineAlt || osAlt;
            var shift = engineShift || osShift;
            if (_ctrl != ctrl || _alt != alt || _shift != shift)
            {
                var sources = engineCtrl == ctrl && engineAlt == alt && engineShift == shift
                    ? ""
                    : $"（引擎 Ctrl/Alt/Shift={engineCtrl}/{engineAlt}/{engineShift}，" +
                      $"系统={osCtrl}/{osAlt}/{osShift}）";
                RedirectLog.Info($"{_key} 已按下，但修饰键不符：需要 Ctrl={_ctrl}/Alt={_alt}/Shift={_shift}，" +
                                 $"当前 Ctrl={ctrl}/Alt={alt}/Shift={shift}{sources}");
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
    /// Key currently held: the engine's view, else the physical state. Both are asked every call -
    /// this is not a fallback that switches paths on an exception, it is the union of two readings
    /// of the same keyboard, which is what the single-mechanism version got wrong for modifiers.
    /// </summary>
    private static bool Held(KeyCode key) => EngineHeld(key) || OsKeyboard.Held(key);

    /// <summary>The engine's own view - the call every hotkey-carrying mod in this install uses.</summary>
    private static bool EngineHeld(KeyCode key) => Input.GetKey(key);
}

/// <summary>
/// The desktop's own keyboard state via <c>GetAsyncKeyState</c>. It answers from the physical
/// keyboard rather than from messages this window happened to receive, which is what makes it
/// useful for a modifier held across a focus change; it is only meaningful while the game is
/// focused, which is the caller's check, because it is the whole desktop's state.
///
/// Deliberately NOT declared on the injected MonoBehaviour: that type is handed to
/// Il2CppInterop's ClassInjector, and keeping a native import plus its virtual-key table out of
/// a type il2cpp has to describe removes a question nobody needs to answer.
/// </summary>
internal static class OsKeyboard
{
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // Win32 virtual-key codes. Left and Right are separate codes, so both sides of a modifier
    // pair have to be asked about - same as on the engine path.
    private const int VkLeftShift = 0xA0;
    private const int VkRightShift = 0xA1;
    private const int VkLeftControl = 0xA2;
    private const int VkRightControl = 0xA3;
    private const int VkLeftAlt = 0xA4;
    private const int VkRightAlt = 0xA5;

    /// <summary>Physical state of one key; false for a key with no virtual-key mapping.</summary>
    public static bool Held(KeyCode key)
    {
        var vKey = VirtualKeyOf(key);
        return vKey != 0 && (GetAsyncKeyState(vKey) & 0x8000) != 0;
    }

    /// <summary>
    /// KeyCode -> Win32 virtual-key code, for exactly the keys <see cref="HotkeySpec"/> accepts
    /// plus the six modifier keys. 0 means "no OS reading for this key", leaving the engine's
    /// answer alone.
    /// </summary>
    private static int VirtualKeyOf(KeyCode key)
    {
        switch (key)
        {
            case KeyCode.LeftShift: return VkLeftShift;
            case KeyCode.RightShift: return VkRightShift;
            case KeyCode.LeftControl: return VkLeftControl;
            case KeyCode.RightControl: return VkRightControl;
            case KeyCode.LeftAlt: return VkLeftAlt;
            case KeyCode.RightAlt: return VkRightAlt;
        }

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
