using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PortableLethe.UnityData;

namespace PortableLethe.UnityData.Tests;

/// <summary>
/// Acceptance harness for PortableLethe.UnityData.
///
///   dotnet run -c Release --project core\UnityData.Tests -- --oracle &lt;unitypy dir&gt;
///
/// What it does:
///   1. ExtractFromCache into run1 and run2 (fresh directories).
///   2. Compare both runs file-by-file (count, total size, per-file SHA-256) => determinism.
///   3. Optionally compare every extracted file against a UnityPy oracle directory (byte-identical
///      SHA-256 comparison; the oracle is produced by tools/oracle_unitypy.py).
///   4. Print a machine-readable summary and set the exit code accordingly.
/// </summary>
internal static class Program
{
    private const string DefaultGameDir = @"C:\Program Files (x86)\Steam\steamapps\common\Limbus Company";

    private static int Main(string[] args)
    {
        string gameDir = Environment.GetEnvironmentVariable("LIMBUS_GAME_DIR") ?? DefaultGameDir;
        string? oracleDir = null;
        int? expectCount = null;
        string? bundleOnly = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--game-dir":
                    gameDir = RequireValue(args, ref i);
                    break;
                case "--oracle":
                    oracleDir = RequireValue(args, ref i);
                    break;
                case "--expect":
                    expectCount = int.Parse(RequireValue(args, ref i));
                    break;
                case "--bundle":
                    bundleOnly = RequireValue(args, ref i);
                    break;
                case "--help":
                case "-h":
                    Console.WriteLine("usage: UnityData.Tests [--game-dir DIR] [--oracle DIR] [--expect N] [--bundle PATH]");
                    return 0;
                default:
                    Console.Error.WriteLine($"unknown argument: {args[i]}");
                    return 2;
            }
        }

        if (bundleOnly is not null)
            return RunBundleOnly(bundleOnly, gameDir, expectCount);

        return RunCacheTest(gameDir, oracleDir, expectCount);
    }

    private static int RunCacheTest(string gameDir, string? oracleDir, int? expectCount)
    {
        string root = Path.Combine(Path.GetTempPath(), "lpd-unitydata-acceptance");
        string run1 = Path.Combine(root, "run1");
        string run2 = Path.Combine(root, "run2");
        ResetDirectory(run1);
        ResetDirectory(run2);

        Console.WriteLine($"== ExtractFromCache run #1 ({gameDir}) ==");
        var result1 = StaticDataExtractor.ExtractFromCache(gameDir, run1, Console.WriteLine);
        if (result1 is null)
        {
            Console.Error.WriteLine("FAIL: ExtractFromCache returned null");
            return 1;
        }

        Console.WriteLine($"== ExtractFromCache run #2 (determinism) ==");
        var result2 = StaticDataExtractor.ExtractFromCache(gameDir, run2, Console.WriteLine);
        if (result2 is null)
        {
            Console.Error.WriteLine("FAIL: second ExtractFromCache returned null");
            return 1;
        }

        var files1 = Snapshot(run1);
        var files2 = Snapshot(run2);

        long total1 = files1.Values.Sum(v => v.Size);
        long total2 = files2.Values.Sum(v => v.Size);
        bool sameNames = files1.Count == files2.Count && files1.Keys.SequenceEqual(files2.Keys, StringComparer.Ordinal);
        bool sameBytes = sameNames && files1.All(kv => files2[kv.Key].Sha256 == kv.Value.Sha256);

        Console.WriteLine();
        Console.WriteLine($"run1: files={files1.Count} total={total1}");
        Console.WriteLine($"run2: files={files2.Count} total={total2}");
        Console.WriteLine($"DETERMINISTIC={(sameBytes && total1 == total2 ? "True" : "False")}");
        Console.WriteLine($"COUNT={result1.FilesWritten}");
        Console.WriteLine($"FILES_ON_DISK={files1.Count}");
        Console.WriteLine($"TOTAL_BYTES={total1}");
        Console.WriteLine($"BUNDLE={result1.BundlePath}");
        Console.WriteLine($"BUNDLE_SHA256={result1.BundleSha256}");

        int compareFailures = 0;
        if (oracleDir is not null)
        {
            Console.WriteLine();
            Console.WriteLine($"== UnityPy oracle comparison ({oracleDir}) ==");
            compareFailures = CompareWithOracle(files1, oracleDir);
            Console.WriteLine($"ORACLE_FILES={CountOracleFiles(oracleDir)}");
            Console.WriteLine($"ORACLE_MATCH={(compareFailures == 0 ? "True" : "False")}");
        }

        bool countOk = expectCount is null || result1.FilesWritten == expectCount;
        if (expectCount is not null)
            Console.WriteLine($"EXPECTED_COUNT={expectCount} COUNT_OK={(countOk ? "True" : "False")}");

        bool ok = sameBytes && total1 == total2 && compareFailures == 0 && countOk;
        Console.WriteLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
        return ok ? 0 : 1;
    }

    private static int RunBundleOnly(string bundlePath, string gameDir, int? expectCount)
    {
        string outDir = Path.Combine(Path.GetTempPath(), "lpd-unitydata-bundle");
        ResetDirectory(outDir);
        var result = StaticDataExtractor.ExtractFromBundle(bundlePath, outDir, Console.WriteLine);
        Console.WriteLine($"COUNT={result.FilesWritten}");
        Console.WriteLine($"TOTAL_BYTES={Snapshot(outDir).Values.Sum(v => v.Size)}");
        Console.WriteLine($"BUNDLE_SHA256={result.BundleSha256}");
        bool ok = expectCount is null || result.FilesWritten == expectCount;
        Console.WriteLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
        return ok ? 0 : 1;
    }

    private sealed record FileInfo(long Size, string Sha256);

    private static SortedDictionary<string, FileInfo> Snapshot(string root)
    {
        var map = new SortedDictionary<string, FileInfo>(StringComparer.Ordinal);
        if (!Directory.Exists(root)) return map;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            byte[] bytes = File.ReadAllBytes(path);
            map[rel] = new FileInfo(bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
        return map;
    }

    private static int CompareWithOracle(SortedDictionary<string, FileInfo> extracted, string oracleDir)
    {
        int compared = 0;
        int mismatched = 0;
        var oracleNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rel, info) in extracted)
        {
            string name = Path.GetFileName(rel);
            oracleNames.Add(name);
            string oraclePath = Path.Combine(oracleDir, name);
            if (!File.Exists(oraclePath))
            {
                Console.WriteLine($"  MISSING_IN_ORACLE {rel}");
                mismatched++;
                continue;
            }
            byte[] oracleBytes = File.ReadAllBytes(oraclePath);
            string oracleSha = Convert.ToHexString(SHA256.HashData(oracleBytes)).ToLowerInvariant();
            compared++;
            if (oracleSha != info.Sha256)
            {
                mismatched++;
                if (mismatched <= 10)
                    Console.WriteLine($"  MISMATCH {rel} extracted={info.Sha256} oracle={oracleSha}");
            }
        }

        int extra = 0;
        if (Directory.Exists(oracleDir))
        {
            foreach (var path in Directory.EnumerateFiles(oracleDir))
            {
                string name = Path.GetFileName(path);
                if (name == "_manifest.json") continue;
                if (!oracleNames.Contains(name))
                {
                    extra++;
                    if (extra <= 10) Console.WriteLine($"  EXTRA_IN_ORACLE {name}");
                }
            }
        }

        Console.WriteLine($"  compared={compared} mismatched={mismatched} extraInOracle={extra}");
        return mismatched;
    }

    private static int CountOracleFiles(string oracleDir)
    {
        if (!Directory.Exists(oracleDir)) return 0;
        return Directory.EnumerateFiles(oracleDir).Count(p => Path.GetFileName(p) != "_manifest.json");
    }

    private static void ResetDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        Directory.CreateDirectory(path);
    }

    private static string RequireValue(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {args[i]}");
        return args[++i];
    }
}
