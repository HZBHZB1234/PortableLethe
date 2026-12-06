# PortableLethe

《边狱公司》(Limbus Company) 的单机私服框架：**解压进游戏根目录即用**，每次启动由启动页询问「原版 / 私服」。

- 选**原版**：完全不加载 BepInEx（doorstop 直接返回），游戏行为等同原版
- 选**私服**：BepInEx 控制台正常弹出 → 自动装依赖、拉服务端与常用模组 → 起本地服务端 → 进游戏
- **Esc / 直接关窗 = 不开游戏直接退出**（不会替你进原版）；右上「设置」可改常用项
- **启动器自更新**（0.1.9 起）：启动时静默查版本，有新版本弹一个独立窗口，一键下载/校验/解压，
  退出游戏后自动覆盖安装（只覆盖不删除，设置与存档不受影响）；可在设置里关闭自动检查或手动检查
- **界面多语言**：默认跟随系统语言（简体中文 / English），设置里可手动切换，
  也能用 `PortableLethe\i18n\<tag>.json` 追加语言而无需重编
- 服务端单用户、无鉴权、SQLite；静态数据与资源全部从**本机**取，不随包分发

## 发布

| 资产 | 地址 |
|---|---|
| 框架包 **v0.1.10**（解压进游戏根目录） | https://github.com/HZBHZB1234/PortableLethe/releases/tag/v0.1.10 （资产名 `PortableLethe-<版本>-win-x64.zip`，同版本附带 `framework-manifest.json` 供启动器自更新使用） |
| 服务端包 **v0.1.6** + 清单（框架自动拉取） | https://github.com/HZBHZB1234/OpenLethe/releases/tag/v0.1.6 |
| Il2CppInterop（Unity 6000 修复） | https://github.com/HZBHZB1234/Il2CppInterop/releases |

框架包与服务端**必须成对**用（本轮：框架 v0.1.10 ↔ 服务端 v0.1.6）。发布动作一键复现见
`packaging\release.ps1`（需要 PowerShell 7：`pwsh -File`，脚本正文含中文且无 BOM），
本轮 release notes 正文在 `packaging\notes\`。

## 验证状态

- 干净安装 → 启动页 → 私服 → 自动拉运行时/服务端/模组 → 起服 → `Steam login complete! uid=1` → 标题画面
  （真机 2026-12-04）
- 平铺升级实测：用生产更新路径把本机 `server\` 从 0.1.5 升到 0.1.6，`plugins\`（含图式构筑插件）、
  `data\`（局内存档）原样保留，起服 `/health` + `/api/GetLimtoChessInfo` 均 200（2026-12-06）
- 新布局离线回归：迁移 / 更新保留 / 坏包回滚三幕 24 断言全过；插件加载 10 项测试全过（2026-12-06）
- `tools/e2e.ps1`：**7/7 PASS**（详见 `docs/04-端到端验收记录.md`）
- `tools/native-test.ps1`：SHA-256 对齐 FIPS 向量；内置 miniz 解压结果与 `Expand-Archive`
  **逐字节一致**（0.1.9 包 310 个文件）
- `tools/fw-update-e2e.ps1`：启动器自更新真机 **16/16 PASS**（弹窗 → 下载 → 校验 → 解压 →
  重启 → 退出后覆盖安装 → 清理 → 用户数据完好）
- 对线上 release 的真实检查（wininet + 302 + TLS）：`releases/latest/download/framework-manifest.json`
  可取，版本比较为「已是最新」，不误弹窗
- 服务端：`dotnet build` 0 警告 0 错误；`dotnet test` 875 项 860 通过（15 项为上游同基线失败）
- 静态数据：本机缓存解出 **2254** 张表，与 UnityPy 逐字节一致

## 组成

| 部分 | 位置 | 说明 |
|---|---|---|
| 启动器 | `doorstop/` | fork 自 `NeighTools/UnityDoorstop`：启动页、设置页、注入闸门、**自更新、i18n**（原生 C） |
| 托管核心 | `core/PortableLethe.Core` | 出口 IP 选路、.NET 运行时、服务端更新、模组同步、起服健康检查 |
| 预加载挂钩 | `core/PortableLethe.Patcher` | BepInEx preloader patcher，在插件加载**之前**跑核心（所以新模组当次生效） |
| 服务端 | `server/`（独立仓库） | 上游 `LEAGUE-OF-NINE/OpenLethe` 的 fork：无鉴权/单用户/SQLite/本地静态数据/DLL 插件 |
| 打包 | `packaging/` | `build-pack.ps1` 出框架包 + 发布用清单；`build-server.ps1` 出服务端包 + 清单 |
| 测试工具 | `tools/` | `e2e.ps1`（私服全链路）、`native-test.ps1`（哈希/解压离线验证）、`fw-update-e2e.ps1`（自更新真机验证）、`click-page.ps1`（按窗口类/按钮点击） |


## 发布包形态（形似 BepInExPack）

```
winhttp.dll                 ← 我们的 doorstop（启动页 + 闸门）
doorstop_config.ini
dotnet/                     ← BepInEx 宿主的 CoreCLR（必需）
BepInEx/
  core/                     ← be.793 + 支持 Unity 6000 的 Il2CppInterop（fork）
  config/ patchers/         ← patchers 里是我们的核心
  unity-libs/6000.3.12.zip  ← 离线生成 interop 用
  plugins/                  ← 空；客户端模组运行时同步（这是游戏侧，不是服务端插件）
PortableLethe/              ← 运行时目录：launcher.json / data / server / runtime / static / state / logs
  data/openlethe.db         ← 账号库（服务端升级不碰）
  server/                   ← 服务端包（平铺，没有版本号子目录）
    plugins/                ← **服务端模组**：丢 dll 进来即可，递归扫描；升级保留
    data/ logs/             ← 服务端/插件的运行时状态与日志，升级保留
```

服务端版本只记在 `PortableLethe\state\server.json`，包内另带 `server-version.json`（手动解压也能被认出来）。
模组安装见 `docs/02-使用说明.md`「服务端模组（DLL 插件）安装」。

包内**不含**：服务端、模组、静态数据、服务端 .NET 运行时、预生成的 interop。
服务端包自带 `plugins\`（空目录 + 说明），升级时框架保留它、`data\`、`logs\`。
这些都在启动时按需处理（首启生成 interop 约 4–6 分钟，控制台可见）。

## 构建

```bat
cd doorstop && build_mingw.bat                     :: 需要 MinGW gcc
cd core && dotnet build PortableLethe.Patcher\PortableLethe.Patcher.csproj -c Release
powershell -File packaging\build-server.ps1 -Version 0.1.5
powershell -File packaging\build-pack.ps1 -Version 0.1.8
```

发布（框架包与服务端各自版本号不同，用 `-Version` / `-PackVersion` 区分）：

```bat
powershell -File packaging\release.ps1 -Version 0.1.5 -PackVersion 0.1.8 ^
    -ServerNotesFile packaging\notes\server-0.1.5.md ^
    -PackNotesFile packaging\notes\framework-0.1.8.md -SkipInterop
```

> `launcher.json` 的读写由 doorstop 内置的 yyjson（MIT，静态编入 `winhttp.dll`，见
> `doorstop/src/windows/vendor/yyjson`）负责：整份文件解析后按键赋值再整体序列化，
> 未知键（含 `ModPolicy.*`）与顺序都会保留，不会再出现「追加键漏逗号」那类坏文件。

## 配置

`PortableLethe/launcher.json`（首次运行自动生成；启动页「设置」可改其中常用项）：

| 键 | 含义 |
|---|---|
| `ServerPort` | 本地服务端端口（默认 5180，仅绑定 127.0.0.1） |
| `ServerManifestUrl` | 服务端清单（我们的 OpenLethe Release） |
| `ServerUpdateMode` | `on`（默认）/`off`：是否从清单更新服务端。`on` 也**只升不降**（清单版本不高于本机就不动）；`off` 完全不联网，只用已装版本 |
| `ModsBaseUrl` / `Mods` | 从 Lethe 云同步的少量常用模组 |
| `AccelMode` / `AccelPrefixes` | `auto`（清单直连→前缀，下载时按归属 + 能力探测排候选）/`proxy`（前缀优先，直连兜底）/`direct`（完全不加速） |
| `GeoEndpoints` / `GeoTimeoutSeconds` | 出口归属探测端点（国内 + 境外混编，并发，**单个可用答案即结论**）与单源预算 |
| `ProbeBytes` / `ProbeDeadlineSeconds` | 能力探测：对**真实 release 资产**拉多少字节、允许多久（默认 256 KB / 8 s） |
| `GeoCacheMinutes` | 归属结果 + 「上次可用清单通道」的记忆时长（默认 360 分钟；只在真要更新时才探测） |
| `ProbeCacheMinutes` | 单资产能力探测结果缓存（默认 30 分钟；任何下载失败立刻作废） |
| `ManifestAttemptSeconds` | 服务端清单**单次**尝试上限（默认 8 s，之后换下一个候选） |
| `RuntimeVersion` / `RuntimeUrls` | 服务端用的 ASP.NET Core 运行时来源 |
| `HealthTimeoutSeconds` / `SkipServerStart` | 起服等待与调试开关 |
| `FrameworkManifestUrl` | 启动器自更新清单（`releases/latest/download/framework-manifest.json`） |
| `FrameworkUpdateMode` | `on`（默认）/`off`：启动时是否检查启动器更新；`off` 完全不联网，设置里仍可手动检查 |
| `Language` | `auto`（默认，跟随系统）/ `zh-Hans` / `en-US` / 任意 `PortableLethe\i18n\<tag>.json` 的标签 |

## 文档

- `docs/00-总体设计.md` — 架构与启动链路
- `docs/06-选路失败复盘.md` — 国内用户为什么会选中直连、现在怎么保证选对（含实测数据）
- `docs/P0-验证记录.md` — doorstop/启动页真机验证
