// MetadataCache.cs - 启动即自愈的缓存门控（BepInEx 集成层，非 Python 移植部分）。
//
// 职责：
//   1. 以 GameAssembly.dll 的 SHA-256 为配对键；命中即跳过（毫秒级）。
//   2. 需要时跑五阶段流水线，原子替换 BepInEx\decrypted-metadata.dat。
//   3. 状态与日志写 PortableLethe\state / PortableLethe\logs。
//   4. 失败时保留旧产物并返回 false；由 shim 决定是否继续 BepInEx。
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PortableLethe.Shim.Metadata
{
    public sealed class CachePaths
    {
        public string GameRoot;
        public string RootDir;        // PortableLethe
        public string LogDir;         // PortableLethe\logs
        public string StateDir;       // PortableLethe\state
        public string ConfigDir;      // PortableLethe\config
        public string BepInExDir;
        public string GameAssembly;
        public string EncryptedMetadata;
        public string Artifact;       // BepInEx\decrypted-metadata.dat (BepInEx.cfg target)
        public string StateFile;      // PortableLethe\state\metadata.json
        public string LogFile;        // PortableLethe\logs\metadata.log
        public string ErrorLog;       // PortableLethe\logs\metadata-error.log
        public string ConfigFile;     // PortableLethe\config\metadata.ini
        public string WorkDir;        // PortableLethe\state\metadata-build

        public static CachePaths Detect(string gameRoot)
        {
            var p = new CachePaths();
            p.GameRoot = gameRoot;
            p.RootDir = Path.Combine(gameRoot, "PortableLethe");
            p.LogDir = Path.Combine(p.RootDir, "logs");
            p.StateDir = Path.Combine(p.RootDir, "state");
            p.ConfigDir = Path.Combine(p.RootDir, "config");
            p.BepInExDir = Path.Combine(gameRoot, "BepInEx");
            p.GameAssembly = Path.Combine(gameRoot, "GameAssembly.dll");
            p.EncryptedMetadata = FindEncryptedMetadata(gameRoot);
            p.Artifact = Path.Combine(p.BepInExDir, "decrypted-metadata.dat");
            p.StateFile = Path.Combine(p.StateDir, "metadata.json");
            p.LogFile = Path.Combine(p.LogDir, "metadata.log");
            p.ErrorLog = Path.Combine(p.LogDir, "metadata-error.log");
            p.ConfigFile = Path.Combine(p.ConfigDir, "metadata.ini");
            p.WorkDir = Path.Combine(p.StateDir, "metadata-build");
            return p;
        }

        /// <summary>探测加密 metadata：{GameRoot}\*_Data\il2cpp_data\Metadata\global-metadata.dat。</summary>
        public static string FindEncryptedMetadata(string gameRoot)
        {
            try
            {
                foreach (var dataDir in Directory.GetDirectories(gameRoot, "*_Data"))
                {
                    string cand = Path.Combine(dataDir, "il2cpp_data", "Metadata", "global-metadata.dat");
                    if (File.Exists(cand)) return cand;
                }
                foreach (var dataDir in Directory.GetDirectories(gameRoot, "*_Data"))
                {
                    string md = Path.Combine(dataDir, "il2cpp_data", "Metadata");
                    if (Directory.Exists(md))
                    {
                        var files = Directory.GetFiles(md, "*.dat");
                        if (files.Length > 0) return files[0];
                    }
                }
            }
            catch (Exception) { }
            return null;
        }
    }

    public sealed class EnsureResult
    {
        public bool Ok;             // 产物可用（跳过或刚生成）
        public bool Skipped;        // 命中缓存门
        public string Reason;       // 未跳过/失败原因
        public string GaSha256;
        public string ArtifactSha256;
        public long ArtifactSize;
        public double ElapsedSec;
        public Dictionary<string, string> Verdicts = new Dictionary<string, string>();
    }

    public static class MetadataCache
    {
        public const int Version = 39;
        public const uint MetadataSanity = 0xFAB11BAF;

        // ---------------------------------------------------------------- 入口

        public static EnsureResult EnsureFresh(CachePaths p, Action<string> log)
        {
            return EnsureFresh(p, log, null);
        }

        public static EnsureResult EnsureFresh(CachePaths p, Action<string> log, Action<string> trace)
        {
            var res = new EnsureResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (log == null) log = s => { };
            if (trace == null) trace = s => { };

            try
            {
                trace("EnsureFresh 进入");
                if (!File.Exists(p.GameAssembly))
                {
                    res.Reason = "GameAssembly.dll 不存在：" + p.GameAssembly;
                    LogError(p, res.Reason);
                    return res;
                }
                if (p.EncryptedMetadata == null || !File.Exists(p.EncryptedMetadata))
                {
                    res.Reason = "未找到加密 global-metadata.dat（自动探测失败）";
                    LogError(p, res.Reason);
                    return res;
                }
                trace("存在性检查通过");

                var cfg = Config.Load(p.ConfigFile);
                trace("配置读取完成 Enabled=" + cfg.Enabled + " Version=" + cfg.Version);

                // ---- 快速路径：GA 大小/时间戳未变且产物校验通过 → 跳过 --------------
                var state = State.Load(p.StateFile);
                var gaInfo = new FileInfo(p.GameAssembly);
                string why = "未校验";
                trace("状态文件载入完成 state=" + (state == null ? "无" : state.GaSha256));
                if (state != null && state.GaSize == gaInfo.Length &&
                    state.GaMtimeUtcTicks == gaInfo.LastWriteTimeUtc.Ticks &&
                    ArtifactLooksValid(p.Artifact, state.ArtifactSize, out why))
                {
                    res.Ok = true;
                    res.Skipped = true;
                    res.Reason = "GameAssembly 未变化且产物校验通过";
                    res.GaSha256 = state.GaSha256;
                    res.ArtifactSha256 = state.ArtifactSha256;
                    res.ArtifactSize = state.ArtifactSize;
                    log("  [metadata] 缓存命中（快速路径），跳过解密");
                    return res;
                }

                if (!cfg.Enabled)
                {
                    res.Reason = "配置 Enabled=false，且缓存的产物不属于当前 GameAssembly";
                    log("  [metadata] " + res.Reason);
                    return res;
                }

                // ---- 计算 GA 哈希（配对键） ---------------------------------------
                trace("开始计算 GameAssembly SHA-256（约 140 MB，需数秒）");
                string gaSha = Sha256File(p.GameAssembly);
                res.GaSha256 = gaSha;
                trace("GA SHA-256 完成：" + gaSha);

                if (state != null && string.Equals(state.GaSha256, gaSha, StringComparison.OrdinalIgnoreCase) &&
                    ArtifactLooksValid(p.Artifact, state.ArtifactSize, out why))
                {
                    state.GaSize = gaInfo.Length;
                    state.GaMtimeUtcTicks = gaInfo.LastWriteTimeUtc.Ticks;
                    State.Save(p.StateFile, state);
                    res.Ok = true;
                    res.Skipped = true;
                    res.Reason = "GA 哈希命中且产物校验通过";
                    res.ArtifactSize = state.ArtifactSize;
                    res.ArtifactSha256 = state.ArtifactSha256;
                    log("  [metadata] 缓存命中（GA sha256=" + Short(gaSha) + "），跳过解密");
                    return res;
                }

                // ---- 需要重新解密 --------------------------------------------------
                log("  [metadata] 需要解密：GA sha256=" + Short(gaSha)
                    + " 旧产物状态=" + (state == null ? "无记录" : Short(state.GaSha256)) + "（" + why + "）");

                // ---- 注：这里曾有一条「外部流水线」分支（spawn LctaMetaCli.exe 到独立
                // 进程跑五阶段流水线），2026-09-25 已移除。原因：
                //   ① 它建立在一个**错误诊断**上（「shim 阶段不能跑重活」）；
                //   ② 真正的根因是 doorstop 的 GetProcAddress hook 并发竞态，已修复；
                //   ③ A/B 对照已证明修复版 doorstop 下**在 shim 内跑流水线 1.7s 成功**；
                //   ④ 它并不提供稳健性 —— CreateProcessW 同样是 .NET P/Invoke，也要走
                //      被 hook 的 GetProcAddress，hook 坏时两条路崩在同一处，且外部分支
                //      崩得更早（还没做任何事）。
                // ⇒ 直接在本进程内跑流水线（下方代码），并保留 [probe] 探针便于日后定位。

                log("  [metadata] 开始五阶段流水线（游戏窗口此时无响应属正常）...");
                trace("进入五阶段流水线");

                // ---- 细粒度探针（补 9/24 的诊断盲区）--------------------------------
                // 9/24 的崩溃只留下「进入五阶段流水线」这一行，无法判断到底崩在
                // ① Directory.CreateDirectory ② RecoveryPipeline.Run 的 JIT
                // （首次 JIT 会强制类型解析 → 加载 Iced.dll，是 shim 里第一次加载托管程序集）
                // 还是 ③ 流水线内部。这组探针让 trace 的最后一行直接就是崩点。
                // 每次「需要解密」时都会走到这里（流水线固定在本进程内跑）。
                bool wdExists = Directory.Exists(p.WorkDir);
                trace("  [probe] 1/6 WorkDir exists=" + wdExists);
                if (wdExists)
                {
                    try { Directory.Delete(p.WorkDir, true); } catch (Exception) { }
                    trace("  [probe] 2/6 WorkDir deleted");
                }
                Directory.CreateDirectory(p.WorkDir);
                trace("  [probe] 3/6 CreateDirectory 完成");

                var opt = new RecoveryOptions
                {
                    DllPath = p.GameAssembly,
                    MetadataPath = p.EncryptedMetadata,
                    OutDir = p.WorkDir,
                    Name = "decrypted",
                    Version = cfg.Version,
                    OnLog = s => { log(s); trace("  " + s); }
                };
                trace("  [probe] 4/6 即将 RecoveryPipeline.Run（下一步：JIT + 类型/程序集解析）");
                RecoveryResult rr = RecoveryPipeline.Run(opt);
                trace("  [probe] 5/6 RecoveryPipeline.Run 已返回");
                trace("流水线返回 success=" + rr.Success + " elapsed=" + rr.ElapsedSec);
                trace("  [probe] 6/6 进入产物后处理");

                string produced = Path.Combine(p.WorkDir, "decrypted-standard.dat");

                // 注：verdicts 的 PASS/REVIEW/FAIL 判定已在 RecoveryPipeline.Finish() 里
                // 汇总成 rr.Success，这里不再重复计算（原先那段是死代码）。
                if (!rr.Success || !File.Exists(produced))
                {
                    res.Reason = "流水线未成功（verdicts=" + VerdictsText(rr.Verdicts) + "）";
                    LogError(p, res.Reason);
                    return res;
                }
                trace("产物存在，开始头部自检");

                // 产物自检：头部 sanity + version
                byte[] head = ReadHead(produced, 8);
                if (head == null || head.Length < 8 ||
                    BitConverter.ToUInt32(head, 0) != MetadataSanity ||
                    BitConverter.ToUInt32(head, 4) != (uint)cfg.Version)
                {
                    res.Reason = "产物头部非法（sanity/version 不符）";
                    LogError(p, res.Reason);
                    return res;
                }

                trace("计算产物 SHA-256");
                string artSha = Sha256File(produced);
                long artSize = new FileInfo(produced).Length;
                trace("原子替换 -> " + p.Artifact);
                AtomicReplace(produced, p.Artifact);
                trace("原子替换完成");

                var newState = new State();
                newState.Format = "portablelethe-metadata/1";
                newState.GaSha256 = gaSha;
                newState.GaSize = gaInfo.Length;
                newState.GaMtimeUtcTicks = gaInfo.LastWriteTimeUtc.Ticks;
                newState.MetadataEncSha256 = Sha256File(p.EncryptedMetadata);
                newState.MetadataEncSize = new FileInfo(p.EncryptedMetadata).Length;
                newState.ArtifactSha256 = artSha;
                newState.ArtifactSize = artSize;
                newState.Version = cfg.Version;
                newState.BuiltAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz");
                newState.ElapsedSec = rr.ElapsedSec;
                newState.Verdicts = rr.Verdicts;
                newState.Review = CollectReview(rr);
                newState.Top1Va = CollectTop1(rr);
                string newStatePath = p.StateFile;
                trace("写状态文件 -> " + newStatePath);
                State.Save(p.StateFile, newState);
                trace("状态文件写入完成，清理工作目录");

                try { Directory.Delete(p.WorkDir, true); } catch (Exception) { }

                res.Ok = true;
                res.Skipped = false;
                res.Reason = "已重新生成";
                res.ArtifactSha256 = artSha;
                res.ArtifactSize = artSize;
                foreach (var kv in rr.Verdicts) res.Verdicts[kv.Key] = kv.Value;
                log("  [metadata] 完成：size=" + artSize + " sha256=" + Short(artSha)
                    + " verdicts=" + VerdictsText(rr.Verdicts));
            }
            catch (Exception e)
            {
                res.Ok = false;
                res.Reason = "异常：" + e;
                LogError(p, res.Reason);
            }
            finally
            {
                sw.Stop();
                res.ElapsedSec = Math.Round(sw.Elapsed.TotalMilliseconds / 1000.0, 1);
            }
            return res;
        }

        // ---------------------------------------------------------------- 工具

        public static bool ArtifactLooksValid(string path, long expectedSize, out string why)
        {
            why = "";
            try
            {
                if (!File.Exists(path)) { why = "产物缺失"; return false; }
                var fi = new FileInfo(path);
                if (expectedSize > 0 && fi.Length != expectedSize)
                {
                    why = string.Format("产物大小不符（{0} != {1}）", fi.Length, expectedSize);
                    return false;
                }
                byte[] head = ReadHead(path, 8);
                if (head == null || head.Length < 8 ||
                    BitConverter.ToUInt32(head, 0) != MetadataSanity ||
                    BitConverter.ToUInt32(head, 4) != (uint)Version)
                {
                    why = "产物头部非法";
                    return false;
                }
                why = "OK";
                return true;
            }
            catch (Exception e)
            {
                why = "产物校验异常：" + e.Message;
                return false;
            }
        }

        /// <summary>
        /// True only when the existing artifact belongs to the CURRENT GameAssembly
        /// (state fingerprint matches) and passes the artifact self-check. Used as
        /// the safe fallback when a fresh heal failed; stale build artifacts are
        /// never reused.
        /// </summary>
        public static bool ExistingArtifactUsable(CachePaths p, out string why)
        {
            why = "";
            try
            {
                if (!File.Exists(p.GameAssembly)) { why = "GameAssembly missing"; return false; }
                var st = State.Load(p.StateFile);
                if (st == null) { why = "no state record"; return false; }
                var ga = new FileInfo(p.GameAssembly);
                if (st.GaSize != ga.Length ||
                    st.GaMtimeUtcTicks != ga.LastWriteTimeUtc.Ticks)
                {
                    why = "artifact belongs to a different GameAssembly";
                    return false;
                }
                if (!ArtifactLooksValid(p.Artifact, st.ArtifactSize, out why))
                    return false;
                why = "OK";
                return true;
            }
            catch (Exception e)
            {
                why = "artifact lookup failed: " + e.Message;
                return false;
            }
        }

        private static byte[] ReadHead(string path, int n)
        {
            using (var fs = File.OpenRead(path))
            {
                var buf = new byte[n];
                int read = fs.Read(buf, 0, n);
                if (read < n) Array.Resize(ref buf, read);
                return buf;
            }
        }

        /// <summary>原子替换：先写临时文件再 Move/Replace，避免中途留下半成品。</summary>
        public static void AtomicReplace(string src, string dst)
        {
            string tmp = dst + ".tmp";
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception) { }
            File.Copy(src, tmp, true);
            if (File.Exists(dst))
            {
                try
                {
                    File.Replace(tmp, dst, null);
                    return;
                }
                catch (Exception) { }
            }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
        }

        /// <summary>纯托管 SHA-256（见 Sha256Pure 注释：shim 内不得触发原生加密库加载）。</summary>
        public static string Sha256File(string path)
        {
            return Sha256Pure.HashFileHex(path);
        }

        private static string Short(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return "(null)";
            return hex.Length > 12 ? hex.Substring(0, 12) + "…" : hex;
        }

        private static string VerdictsText(Dictionary<string, string> v)
        {
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var kv in v)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.Append('}').ToString();
        }

        private static List<string> CollectReview(RecoveryResult rr)
        {
            var outp = new List<string>();
            try
            {
                var stages = rr.Report.Get("stages") as JObj;
                if (stages == null) return outp;
                var solve = stages.Get("solve") as JObj;
                if (solve == null) return outp;
                var review = solve.Get("review");
                if (review is List<string> lst) return new List<string>(lst);
                if (review is System.Collections.IEnumerable en)
                    foreach (var o in en) if (o != null) outp.Add(o.ToString());
            }
            catch (Exception) { }
            return outp;
        }

        private static string CollectTop1(RecoveryResult rr)
        {
            try
            {
                var stages = rr.Report.Get("stages") as JObj;
                if (stages == null) return null;
                var loc = stages.Get("locate") as JObj;
                if (loc == null) return null;
                object t = loc.Get("top1");
                if (t == null) return null;
                return "0x" + Convert.ToUInt64(t).ToString("X");
            }
            catch (Exception) { return null; }
        }

        // ---------------------------------------------------------------- 日志/配置/状态

        public static void Log(CachePaths p, string msg)
        {
            try
            {
                File.AppendAllText(p.LogFile,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        public static void LogError(CachePaths p, string msg)
        {
            try
            {
                File.AppendAllText(p.ErrorLog,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        public sealed class Config
        {
            public bool Enabled = true;
            public int Version = 39;

            public static Config Load(string path)
            {
                var c = new Config();
                try
                {
                    if (!File.Exists(path)) return c;
                    foreach (var line in File.ReadAllLines(path))
                    {
                        string t = line.Trim();
                        if (t.Length == 0 || t.StartsWith("#") || t.StartsWith(";") || t.StartsWith("[")) continue;
                        int eq = t.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = t.Substring(0, eq).Trim().ToLowerInvariant();
                        string v = t.Substring(eq + 1).Trim();
                        if (k == "enabled") c.Enabled = !(v == "false" || v == "0" || v == "no");
                        else if (k == "version") { int n; if (int.TryParse(v, out n)) c.Version = n; }
                    }
                }
                catch (Exception) { }
                return c;
            }

            public static void WriteDefault(string path)
            {
                try
                {
                    if (File.Exists(path)) return;
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path,
                        "; PortableLethe metadata 自动解密\r\n" +
                        "; Enabled=false 可关闭自动解密（需已有有效的 BepInEx/decrypted-metadata.dat）\r\n" +
                        "Enabled = true\r\n" +
                        "; IL2CPP metadata 版本表（当前仅支持 39）\r\n" +
                        "Version = 39\r\n",
                        new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }

        public sealed class State
        {
            public string Format;
            public string GaSha256;
            public long GaSize;
            public long GaMtimeUtcTicks;
            public string MetadataEncSha256;
            public long MetadataEncSize;
            public string ArtifactSha256;
            public long ArtifactSize;
            public int Version;
            public string BuiltAt;
            public double ElapsedSec;
            public Dictionary<string, string> Verdicts = new Dictionary<string, string>();
            public List<string> Review = new List<string>();
            public string Top1Va;

            public static State Load(string path)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    string t = File.ReadAllText(path);
                    if (string.IsNullOrEmpty(t) || t.IndexOf("\"format\"", StringComparison.Ordinal) < 0) return null;
                    var s = new State();
                    s.Format = JsonRead.GetString(t, "format");
                    s.GaSha256 = JsonRead.GetString(t, "ga_sha256");
                    s.GaSize = JsonRead.GetNumber(t, "ga_size") ?? 0;
                    s.GaMtimeUtcTicks = JsonRead.GetNumber(t, "ga_mtime_utc_ticks") ?? 0;
                    s.MetadataEncSha256 = JsonRead.GetString(t, "metadata_enc_sha256");
                    s.MetadataEncSize = JsonRead.GetNumber(t, "metadata_enc_size") ?? 0;
                    s.ArtifactSha256 = JsonRead.GetString(t, "artifact_sha256");
                    s.ArtifactSize = JsonRead.GetNumber(t, "artifact_size") ?? 0;
                    s.Version = (int)(JsonRead.GetNumber(t, "version") ?? 39);
                    s.BuiltAt = JsonRead.GetString(t, "built_at");
                    s.Top1Va = JsonRead.GetString(t, "top1_va");
                    s.Review = JsonRead.GetStringArray(t, "review");
                    string vobj = JsonRead.GetObjectText(t, "verdicts");
                    if (vobj != null)
                    {
                        foreach (var k in new[] { "locate", "extract", "verify", "solve", "rebuild" })
                        {
                            string v = JsonRead.GetString(vobj, k);
                            if (v != null) s.Verdicts[k] = v;
                        }
                    }
                    return s;
                }
                catch (Exception) { return null; }
            }

            public static void Save(string path, State s)
            {
                var o = new JObj();
                o.Add("format", "portablelethe-metadata/1");
                o.Add("ga_sha256", s.GaSha256);
                o.Add("ga_size", s.GaSize);
                o.Add("ga_mtime_utc_ticks", s.GaMtimeUtcTicks);
                o.Add("metadata_enc_sha256", s.MetadataEncSha256);
                o.Add("metadata_enc_size", s.MetadataEncSize);
                o.Add("artifact_sha256", s.ArtifactSha256);
                o.Add("artifact_size", s.ArtifactSize);
                o.Add("version", s.Version);
                o.Add("built_at", s.BuiltAt);
                o.Add("elapsed_sec", s.ElapsedSec);
                var v = new JObj();
                foreach (var kv in s.Verdicts) v.Add(kv.Key, kv.Value);
                o.Add("verdicts", v);
                o.Add("review", s.Review);
                o.Add("top1_va", s.Top1Va);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, Json.Dump(o) + "\n", new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
        }
    }
}
