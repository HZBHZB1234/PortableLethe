// RecoveryPipeline.cs - 五阶段编排（移植自 universal/pipeline.py + webutils/metadata_recovery/pipeline.py）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace PortableLethe.Shim.Metadata
{
    public sealed class RecoveryOptions
    {
        public string DllPath;
        public string MetadataPath;
        public int Version = 39;
        public string OutDir;
        public string Name = "standard-rebuilt";
        public Action<string> OnLog;
        public Profile PreloadedProfile;      // 非空则跳过定位/提取（阶段隔离调试用）
    }

    public sealed class RecoveryResult
    {
        public bool Success;
        public JObj Report;
        public string StandardPath;
        public string ProfilePath;
        public string RunDir;
        public double ElapsedSec;
        public byte[] Standard;
        public Profile Profile;
        public Solution Solution;
        public Dictionary<string, string> Verdicts = new Dictionary<string, string>();
    }

    public static class RecoveryPipeline
    {
        public static RecoveryResult Run(RecoveryOptions opt)
        {
            var sw = Stopwatch.StartNew();
            Action<string> log = opt.OnLog ?? (s => { });

            // ---- 诊断探针（2026-09-25 加入）------------------------------------
            // 9/24 的崩溃连「阶段 1/5」都没打出来，说明崩点在：
            //   ① 本方法的 JIT（则本行也不会出现，上一条 trace 停在「即将 Run」）
            //   ② 方法体前 20 行（JObj 构造 / Directory.CreateDirectory / 局部变量初始化）
            //   ③ log("阶段 1/5") 之前的类型解析
            // 这几行 log 会同时写 lcta-metadata.log 与 lcta-boot-trace.log。
            log("  [probe] R0 Run() 方法体已进入（说明 JIT 已完成）");

            var report = new JObj();
            report.Add("version", opt.Version);
            var stages = new JObj();
            report.Add("stages", stages);
            var verdicts = new JObj();
            report.Add("verdicts", verdicts);
            log("  [probe] R1 JObj 构造完成");

            var result = new RecoveryResult();
            result.Report = report;
            result.RunDir = opt.OutDir;
            if (!string.IsNullOrEmpty(opt.OutDir)) Directory.CreateDirectory(opt.OutDir);
            log("  [probe] R2 RecoveryResult + CreateDirectory(OutDir) 完成");

            Profile profile = opt.PreloadedProfile;
            byte[] metadata = null;
            PEImage image = null;
            log("  [probe] R3 局部变量就绪，即将进入定位阶段");

            if (profile == null)
            {
                // ---- 1. 定位 --------------------------------------------------------
                log("阶段 1/5（定位）：xorshift 字节模板扫描 + 反汇编特征评分 ...");
                log("  [probe] R4 即将 PeLoader.Load（读入 GameAssembly）");
                image = PeLoader.Load(opt.DllPath);
                log("  [probe] R5 PeLoader.Load 完成");
                var hits = XorShiftScanner.ScanPe(image);
                log("  [probe] R6 ScanPe 完成 hits=" + hits.Count);
                var cands = InitLocator.Locate(image, 5);
                log("  [probe] R7 InitLocator.Locate 完成 cands=" + cands.Count);

                var candArr = new List<object>();
                foreach (var c in cands)
                {
                    candArr.Add(new JObj()
                        .Add("ea", c.Ea)
                        .Add("xorshift_loops", c.XorShiftLoops)
                        .Add("oword", c.Oword)
                        .Add("imm64", c.Imm64)
                        .Add("table_ref", c.TableRef)
                        .Add("global_write", c.GlobalWrite)
                        .Add("calls", c.Calls)
                        .Add("score", c.Score));
                }
                var locStage = new JObj();
                locStage.Add("xorshift_hits", hits.Count);
                locStage.Add("candidates", candArr);
                locStage.Add("top1", cands.Count > 0 ? (object)cands[0].Ea : null);
                stages.Add("locate", locStage);
                verdicts.Add("locate", cands.Count > 0 ? "PASS" : "FAIL");
                result.Verdicts["locate"] = cands.Count > 0 ? "PASS" : "FAIL";
                log(string.Format("  定位：xorshift 命中 {0} 处，候选 {1} 个，{2}",
                    hits.Count, cands.Count, cands.Count > 0 ? string.Format("top1=0x{0:X}", cands[0].Ea) : "无候选"));
                if (cands.Count == 0) { Finish(result, report, sw, log); return result; }

                ulong initVa = cands[0].Ea;

                // ---- 2. 提取 --------------------------------------------------------
                log(string.Format("阶段 2/5（提取）：对 0x{0:X} 指令级参数提取 ...", initVa));
                var ext = ParamExtractor.ExtractFromDisasm(image, initVa);
                profile = Profile.FromExtraction(ext);

                var secArr = new List<object>();
                foreach (var s in ext.Sections)
                    secArr.Add(new JObj().Add("size_off", s.SizeOff).Add("offset_off", s.OffsetOff)
                        .Add("adj", s.Adj).Add("seed", s.Seed.HasValue ? (object)("0x" + s.Seed.Value.ToString("X")) : null));
                var extStage = new JObj();
                extStage.Add("func_ea", initVa);
                extStage.Add("header_size", ext.HeaderSize.HasValue ? (object)ext.HeaderSize.Value : null);
                extStage.Add("header_seed", ext.HeaderSeed.HasValue ? (object)("0x" + ext.HeaderSeed.Value.ToString("X")) : null);
                extStage.Add("table_addr", ext.HexOrNull(ext.TableAddr));
                extStage.Add("sections", secArr);
                extStage.Add("errors", ext.Errors);
                stages.Add("extract", extStage);
                string exVerdict = ext.Errors.Count == 0 ? "PASS" : "FAIL";
                verdicts.Add("extract", exVerdict);
                result.Verdicts["extract"] = exVerdict;
                log(string.Format("  提取：header_size={0} seed={1} table={2} sections={3} errors={4}",
                    ext.HeaderSize, ext.HexOrNull(ext.HeaderSeed), ext.HexOrNull(ext.TableAddr),
                    ext.Sections.Count, ext.Errors.Count == 0 ? "无" : string.Join("; ", ext.Errors)));
                if (ext.Errors.Count > 0) { Finish(result, report, sw, log); return result; }
            }
            else
            {
                log("阶段 1-2/5（定位+提取）：使用外部传入 profile，跳过。");
            }
            result.Profile = profile;

            // ---- 3. 验证 -----------------------------------------------------------
            log("阶段 3/5（验证）：header 解密 + 布局自动判定 + 节段结构门 ...");
            metadata = File.ReadAllBytes(opt.MetadataPath);
            JObj vres = StructuralVerifier.Verify(metadata, profile);
            string vLayout = null;
            object layoutObj = vres.Get("layout");
            if (layoutObj is JObj lo) vLayout = lo.Get("best") as string;

            var verStage = new JObj();
            verStage.Add("layout", vLayout);
            verStage.Add("gates", vres.Get("gates"));
            stages.Add("verify", verStage);
            string vVerdict = (string)vres.Get("verdict");
            verdicts.Add("verify", vVerdict);
            result.Verdicts["verify"] = vVerdict;
            log(string.Format("  验证：布局={0} 裁决={1}", vLayout, vVerdict));

            // ---- 4. 求解 -----------------------------------------------------------
            log("阶段 4/5（求解）：31 节锚点间隙链拼装 ...");
            Solution solution;
            try
            {
                solution = SectionSolver.Solve(metadata, profile, opt.Version);
            }
            catch (Exception e)
            {
                var svStage = new JObj();
                svStage.Add("error", e.Message);
                stages.Add("solve", svStage);
                verdicts.Add("solve", "FAIL");
                result.Verdicts["solve"] = "FAIL";
                log(string.Format("  求解失败：{0}", e.Message));
                Finish(result, report, sw, log);
                return result;
            }
            result.Solution = solution;

            var svOk = new JObj();
            svOk.Add("layout", solution.Layout);
            svOk.Add("anchor_slots", solution.AnchorSlots);
            var protObj = new JObj();
            foreach (var kv in solution.Protected.Items)
                protObj.Add(kv.Key, new JObj().Add("entry_index", kv.Value.EntryIndex)
                    .Add("adj", kv.Value.Adj).Add("seed", kv.Value.Seed));
            svOk.Add("protected", protObj);
            svOk.Add("review", solution.Review);
            stages.Add("solve", svOk);
            string sVerdict = solution.Review.Count == 0 ? "PASS" : "REVIEW";
            verdicts.Add("solve", sVerdict);
            result.Verdicts["solve"] = sVerdict;
            log(string.Format("  求解：布局={0} 受保护节={1} review={2}", solution.Layout,
                solution.Protected.Count, solution.Review.Count == 0 ? "无" : string.Join(" | ", solution.Review)));

            // ---- 5. 重建 + 自验证 ---------------------------------------------------
            log("阶段 5/5（重建）：标准文件重建 + 自验证门 ...");
            byte[] std = StandardRebuilder.RebuildStandard(metadata, solution, profile.TableHex, opt.Version);
            var gates = StandardRebuilder.ValidateStandard(std, solution, metadata, profile.TableHex, opt.Version);
            result.Standard = std;

            var rbStage = new JObj();
            rbStage.Add("size", std.Length);
            rbStage.Add("gates", gates);
            stages.Add("rebuild", rbStage);
            bool allGates = true;
            foreach (JObj g in gates) if (g.Get("passed") is bool b && !b) allGates = false;
            string rVerdict = allGates ? "PASS" : "FAIL";
            verdicts.Add("rebuild", rVerdict);
            result.Verdicts["rebuild"] = rVerdict;

            var sb = new System.Text.StringBuilder();
            sb.Append(string.Format("  重建：{0} 字节，", std.Length));
            foreach (JObj g in gates)
                sb.Append(string.Format("{0}={1}；", g.Get("name"), g.Get("passed") is bool pb && pb ? "PASS" : "FAIL"));
            log(sb.ToString());

            if (!string.IsNullOrEmpty(opt.OutDir))
            {
                string stdPath = Path.Combine(opt.OutDir, opt.Name + "-standard.dat");
                File.WriteAllBytes(stdPath, std);
                string profPath = Path.Combine(opt.OutDir, opt.Name + "-profile.json");
                var profObj = profile.ToJson();
                profObj.Add("solution", SolutionToJson(solution));
                File.WriteAllText(profPath, Json.Dump(profObj), new System.Text.UTF8Encoding(false));
                result.StandardPath = stdPath;
                result.ProfilePath = profPath;

                var outputs = new JObj();
                outputs.Add("standard", stdPath);
                outputs.Add("profile", profPath);
                report.Add("outputs", outputs);
            }

            Finish(result, report, sw, log);
            return result;
        }

        private static void Finish(RecoveryResult result, JObj report, Stopwatch sw, Action<string> log)
        {
            sw.Stop();
            result.ElapsedSec = Math.Round(sw.Elapsed.TotalMilliseconds / 1000.0, 1, MidpointRounding.ToEven);
            report.Add("elapsed_sec", result.ElapsedSec);
            bool anyVerdict = result.Verdicts.Count > 0;
            bool ok = anyVerdict;
            foreach (var kv in result.Verdicts) if (kv.Value != "PASS" && kv.Value != "REVIEW") ok = false;
            result.Success = ok;
            log(string.Format("流水线完成：success={0} verdicts={1}", ok, VerdictsText(result.Verdicts)));
            if (!string.IsNullOrEmpty(result.RunDir))
            {
                try
                {
                    File.WriteAllText(Path.Combine(result.RunDir, "run-report.json"), Json.Dump(report),
                        new System.Text.UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }

        private static string VerdictsText(Dictionary<string, string> v)
        {
            var sb = new System.Text.StringBuilder("{");
            bool first = true;
            foreach (var kv in v)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append('\'').Append(kv.Key).Append("': '").Append(kv.Value).Append('\'');
            }
            return sb.Append('}').ToString();
        }

        public static JObj SolutionToJson(Solution s)
        {
            var o = new JObj();
            var secs = new JObj();
            foreach (var kv in s.Sections.Items)
                secs.Add(kv.Key, new JObj().Add("custom_entry_index", kv.Value.CustomEntryIndex)
                    .Add("physical_offset_adjustment", kv.Value.PhysicalOffsetAdjustment));
            o.Add("sections", secs);

            var prot = new JObj();
            foreach (var kv in s.Protected.Items)
                prot.Add(kv.Key, new JObj().Add("entry_index", kv.Value.EntryIndex)
                    .Add("adj", kv.Value.Adj).Add("seed", kv.Value.Seed));
            o.Add("protected", prot);

            var ev = new JObj();
            foreach (var kv in s.EvidenceMap.Items)
            {
                var e = new JObj();
                e.Add("physical", kv.Value.Physical);
                if (kv.Value.Protected) e.Add("protected", true);
                if (kv.Value.ZeroSize) e.Add("zero_size", true);
                ev.Add(kv.Key, e);
            }
            o.Add("evidence", ev);
            o.Add("layout", s.Layout);
            o.Add("entries", StructuralVerifier.EntriesToJson(s.Entries));
            o.Add("anchor_slots", s.AnchorSlots);
            o.Add("review", s.Review);
            return o;
        }
    }
}
