# 第三方组件与许可（THIRD-PARTY NOTICES）

本发布包内含/派生自以下开源作品。修改过的 LGPL 组件，其对应源码均已公开在我们的仓库中。

| 组件 | 版本 | 许可证 | 是否修改 | 源码 |
|---|---|---|---|---|
| BepInEx | 6.0.0-be.793 | LGPL-2.1 | 未修改（原样二进制） | https://github.com/BepInEx/BepInEx |
| UnityDoorstop | 上游 master（fork） | LGPL-2.1 | **已修改**：启动页、设置页、`il2cpp_init` 闸门、残留服务端清理 | https://github.com/HZBHZB1234/UnityDoorstop |
| Il2CppInterop | 1.5.3（fork） | LGPL-3.0 | **已修改**：Unity 6 `Class::GetFieldDefaultValue` 签名、`Il2CppExportResolver`（惰性句柄 + 缺失导出占位） | https://github.com/HZBHZB1234/Il2CppInterop （分支 `limbusprivate-unity6`） |
| .NET (CoreCLR / ASP.NET Core runtime) | 6.0.7（随包） / 9.0.11（运行时下载） | MIT | 未修改 | https://github.com/dotnet/runtime |
| yyjson | 0.13.0（单文件，静态编入 `winhttp.dll`） | MIT | 未修改（以 `-DYYJSON_DISABLE_FILE/-DYYJSON_DISABLE_INCR_READER/-DYYJSON_DISABLE_UTILS` 编译） | https://github.com/ibireme/yyjson |
| miniz | 3.0.2（单文件，静态编入 `winhttp.dll`） | MIT | 未修改（以 `-DMINIZ_NO_STDIO/-DMINIZ_NO_TIME/-DMINIZ_NO_ARCHIVE_WRITING_APIS` 编译，只保留 zip 读取 + inflate） | https://github.com/richgel999/miniz |
| K4os.Compression.LZ4 | 1.3.8（纯托管，随服务端包分发） | MIT | 未修改 | https://github.com/MiloszKrajewski/K4os.Compression.LZ4 |
| Unity base libraries (`unity-libs/*.zip`) | 6000.3.12 | 随 BepInEx 分发惯例 | 未修改 | https://unity.bepinex.dev/libraries/ |
| chnroutes2（`core/PortableLethe.Core/Data/chnroute-cn.txt`） | 2026-12-05 生成 | 由 APNIC delegated stats 聚合而来 | 未修改（仅取 CIDR 列表，`tools/gen-chnroute.ps1` 可再生） | https://github.com/misakaio/chnroutes2 |
| OpenLethe（服务端） | fork 自上游 | **上游未声明许可证** ⚠️ | **已修改**：见下 | https://github.com/HZBHZB1234/OpenLethe |

## 需要注意的两点

1. **BepInEx / UnityDoorstop / Il2CppInterop 都是 LGPL（2.1 或 3.0）**。我们分发的是修改版二进制，
   因此必须同时提供对应源码——即上表中我们自己的 fork 仓库。若你自行再分发本包，请一并保留
   本文件与上述源码链接。
2. **`OpenLethe` 上游仓库没有任何 LICENSE 文件**。我们按"内部/小范围自用"处理它的 fork 与二进制分发；
   如果要公开发布服务端包，请先与上游作者确认许可，否则存在版权风险。
3. 运行时从 Lethe 云下载的模组（`Lethe.dll`、`ModularSkillScripts.dll`、`motions.dll`）**不随本包分发**，
   版权归其作者，使用需遵守其条款。
