using System.Globalization;
using System.Net;
using System.Reflection;

namespace PortableLethe.Core;

/// <summary>
/// Offline "is this egress address inside mainland China?" table, built from the list embedded
/// at <c>Data/chnroute-cn.txt</c> (regenerate with <c>tools/gen-chnroute.ps1</c>).
///
/// Why a table instead of an API: the geolocation services that could answer this are exactly
/// the ones a mainland-China network cannot reach reliably (403 / timeout), so asking one is a
/// self-defeating dependency — the worse the network, the less we learn. This table costs no
/// request, always answers, and can be unit-tested.
///
/// It is only ever used to <b>order</b> download candidates; a wrong answer costs a few seconds,
/// never a failed launch. Nothing here is a hard gate.
/// </summary>
public static class ChnRoute
{
    private const string ResourceName = "PortableLethe.Core.Data.chnroute-cn.txt";

    private static readonly object Gate = new();
    private static volatile bool _loaded;
    private static uint[] _starts = Array.Empty<uint>();
    private static uint[] _ends = Array.Empty<uint>();

    /// <summary>True when the embedded table was found and parsed.</summary>
    public static bool Available
    {
        get { EnsureLoaded(); return _starts.Length > 0; }
    }

    public static int RangeCount
    {
        get { EnsureLoaded(); return _starts.Length; }
    }

    public static bool Contains(string? ipText) =>
        IPAddress.TryParse((ipText ?? "").Trim(), out var address) && Contains(address);

    public static bool Contains(IPAddress? address)
    {
        if (address is null) return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return false;

        uint value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        EnsureLoaded();

        var lo = 0;
        var hi = _starts.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (value < _starts[mid]) hi = mid - 1;
            else if (value > _ends[mid]) lo = mid + 1;
            else return true;
        }

        return false;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            try
            {
                var ranges = LoadRanges();
                _starts = ranges.Select(r => r.start).ToArray();
                _ends = ranges.Select(r => r.end).ToArray();
                Log.Info($"CN 路由表已加载: {_starts.Length} 段");
            }
            catch (Exception ex)
            {
                Log.Warn($"CN 路由表加载失败（归属判定将退回纯文本识别）: {ex.Message}");
                _starts = Array.Empty<uint>();
                _ends = Array.Empty<uint>();
            }
            _loaded = true;
        }
    }

    private static List<(uint start, uint end)> LoadRanges()
    {
        var assembly = typeof(ChnRoute).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException($"缺少内嵌资源 {ResourceName}");
        using var reader = new StreamReader(stream);

        var raw = new List<(uint start, uint end)>(4096);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (TryParseCidr(line, out var start, out var end)) raw.Add((start, end));
        }

        if (raw.Count == 0) return raw;

        // merged, sorted ranges: one binary search per lookup, no CIDR arithmetic at runtime
        raw.Sort((a, b) => a.start.CompareTo(b.start));
        var merged = new List<(uint start, uint end)>(raw.Count);
        foreach (var range in raw)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                if (range.start <= last.end || (ulong)range.start == (ulong)last.end + 1)
                {
                    if (range.end > last.end) merged[^1] = (last.start, range.end);
                    continue;
                }
            }
            merged.Add(range);
        }

        return merged;
    }

    private static bool TryParseCidr(string text, out uint start, out uint end)
    {
        start = 0;
        end = 0;

        var slash = text.IndexOf('/');
        if (slash <= 0) return false;
        if (!byte.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || length > 32)
            return false;

        var octets = text[..slash].Split('.');
        if (octets.Length != 4) return false;

        var address = 0u;
        foreach (var octet in octets)
        {
            if (!byte.TryParse(octet, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                return false;
            address = (address << 8) | value;
        }

        ulong size = 1UL << (32 - length);
        start = address;
        end = (uint)Math.Min(uint.MaxValue, address + size - 1);
        return true;
    }
}
