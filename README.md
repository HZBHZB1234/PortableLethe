<div align="center">

# PortableLethe

**《边狱公司》(Limbus Company) 单机私服框架 —— 私服与官服共用同一份安装，启动时选一下**

简体中文 · [English](README.en.md)

[![框架版本](https://img.shields.io/badge/version-v0.1.15-crimson)](https://github.com/HZBHZB1234/PortableLethe/releases/latest)
![平台](https://img.shields.io/badge/platform-Windows%20x64-blue)

</div>

---

## 这是什么

Limbus Company 是强制联网的在线游戏。正常的Lethe私服的做法是把游戏请求重定向到私服服务器，代价是需要**额外下载一份游戏实例**、私服与官服**资源不统一会重复下载**、**服务端逻辑无法修改**等等。本项目旨在解决这些问题。

| | Lethe官方私服 | 本项目 |
|---|---|---|
| 磁盘占用 |  两份游戏(额外9GB) | 一份游戏 + 39 MiB 框架 |
| 资源 |  部分情况下与官服不统一，切换时需要重复下载 | 共用本机安装与 Unity 缓存，不重复下载 |
| 服务端模组 | 无法安装 | 跑在本机，可装插件、改数据 |
| 网络 | 依赖在线服务器与 CDN，部分情况下可能速度较慢 | 本机连接，速度快且可完全断网 |

## 下载与安装

**三步装好：**

1. 从 [Releases](https://github.com/HZBHZB1234/PortableLethe/releases/latest) 完成下载
2. 把 zip 里的内容解压到**游戏根目录**（与 `LimbusCompany.exe` 同级）
3. 从 Steam 启动游戏（库页面点「开始游戏」）

装好后目录长这样：

```
Limbus Company\
  LimbusCompany.exe          ← 原有
  winhttp.dll                ← 启动器（我们的 Doorstop fork）
  icon.ico                   ← 启动页 / 设置页的项目图标
  doorstop_config.ini
  dotnet\                    ← BepInEx 宿主用的 CoreCLR
  BepInEx\                   ← core / unity-libs / config / patchers / plugins
  PortableLethe\             ← 运行时目录（设置、日志、服务端、静态数据）
```

首次以私服模式启动会**多花 4–6 分钟**：BepInEx 正在为这个 Unity 版本生成 interop 程序集，同时还要下载服务端预编译包与 .NET 运行时。

## 游玩

![启动页](docs/pic/zh.png)

启动时会出现一个选择面板，选「原版进入」或「私服模式」。

| | 选「原版进入」 | 选「私服模式」 |
|---|---|---|
| 加载 BepInEx | ❌ 完全不加载 | ✅（只读 `BepInEx\plugins\`） |
| 联网 | 与官服一致 | 只连本机（可完全断网） |
| 存档 | 官服云端 | 本机 SQLite（`PortableLethe\data\`） |
| 需要的模组 | 无 | Lethe 等自动同步 |
| 账号 | 官方账号 | 单用户、无鉴权、无注册 |

### 存档面板（改存档不用进游戏）

私服的存档编辑器是服务端自带的一个网页（`http://127.0.0.1:<端口>/dashboard`）。它有两个入口：

| 什么时候 | 怎么进 |
|---|---|
| 游戏**没**启动 | 启动页 →「设置」→ 第一行右侧的「存档面板」→ 会开一个窗口跑服务端并自动打开浏览器；**关掉这个窗口，服务端就停了** |
| 游戏正在跑 | 游戏内按 **Ctrl+9**（浏览器打开当前真正在用的端口；改完回游戏输一次兑换码刷新） |

- 同一时间只会有一个服务端：面板窗口开着的时候选「私服模式」，启动页会先关掉它再把服务端交给游戏。
- 热键可以在 `launcher.json` 的 `DashboardHotkey` 改（如 `F8`、`ctrl+alt+9`；留空就关掉）。
- 想不开浏览器也能进：`PortableLethe\state\dashboard.url` 每次服务端就绪都会重写成当前地址，双击即可，也可以拖到桌面/任务栏。

## 配置

![设置](docs/pic/settingCN.png)

点击「设置」进入设置面板。下面按面板里看到的顺序列一遍（括号里是 `PortableLethe\launcher.json` 的键名，也可以直接改文件）：

- **服务端端口**（`ServerPort`，默认 `5180`）——本机服务端只绑 `127.0.0.1`；被占用就换一个。
- **加速模式**（`AccelMode`，默认 `auto`）——`auto` 自动选路（清单直连 → 加速前缀，下载时按归属与能力探测排候选）/ `proxy` 前缀优先、直连兜底 / `direct` 完全不加速。
- **模组地址**（`ModsBaseUrl`，默认 Lethe 云）——常用模组的下载来源。
- **服务端清单**（`ServerManifestUrl`）——服务端包的更新源，默认是本项目的 OpenLethe Release。
- **缺少资源时**（`AssetFetchMode`，默认 `cdn`）——`cdn` 缺件时回源官方 CDN；`local` 只认硬盘缓存，缺了就报错，**绝不联网**。
- **其它外网请求**（`BlockUnknownHosts`，默认 `true`）——阻断「服务器清单 / API / 资源」三类之外的所有外网请求；排查问题时改 `false`。
- **资源清单来源**（`AssetCatalogSource`，默认 `cdn`）——`cdn` 用官方 CDN 那份，与官服行为一致；`bundled` 用游戏安装目录里那份，只适合离线，否则会凭空算出几百 MB 的"内容更新"。
- **模组更新策略**（`ModPolicy.<文件名>`，默认 `auto`）——在「设置 → 模组」里三行逐项切换：`auto` 跟随更新 / `hold` 冻结在当前版本 / `untracked` 框架完全不碰；`Lethe.dll` 是必需模组，不允许 `untracked`。策略随设置页「保存 / 取消」一起生效。
- **服务端自动更新**（`ServerUpdateMode`，默认 `on`）——只升不降；`off` 完全不联网，只用已装版本。
- **启动器自动检查更新**（`FrameworkUpdateMode`，默认 `on`）——`off` 时启动不联网，但仍可在设置里手动点「检查更新」。
- **语言 / Language**（`Language`，默认 `auto`）——跟随系统 / `简体中文` / `English` / 你自己放进 `PortableLethe\i18n\` 的语言标签（该目录下的 `README.md` 有键名清单）。
- **窗口置顶**（`WindowTopMost`，默认 `false`）——设为 `true` 时启动页、设置页、更新窗和存档面板窗都**保持在其他窗口之上**（旧版本的行为）；默认关闭，任何窗口都能遮挡它们，勾选后保存立即生效。
- **存档面板热键**（`DashboardHotkey`，默认 `ctrl+9`）——游戏内打开存档编辑器的快捷键，支持 `ctrl`/`alt`/`shift` + `F1-F12`/`A-Z`/`0-9`；留空关掉。设置面板里没有这一项，直接改文件。

其余项（`GeoEndpoints`、`ProbeBytes`、`RuntimeUrls`、`HealthTimeoutSeconds` 等）属于选路与运行时细节，含义见 [`docs/02-使用说明.md`](docs/02-使用说明.md)。

## 安装模组

模组分两类，放错地方就不会生效。

**私服模组（客户端插件）**——和普通 BepInEx 私服一样，丢进：

```
Limbus Company\BepInEx\plugins\
    YourMod.dll
```

- 框架启动时还会自己同步 `launcher.json` 里 `Mods` 列出的几个常用模组（`Lethe.dll` 等）。想让某个模组归你自己管，就在设置面板 →「模组更新策略」里把它设成 `untracked`，框架不再检查、下载、替换或删除它。
- `Lethe.dll` 是必需模组，只能选 `auto` / `hold`；`RequiredMods` 里的文件缺失时框架会拒绝启动，不会把你丢进一个登不上的游戏。
- 这个目录里的 `PortableLethe.Redirect.dll` 是框架自己的请求改写插件，**别删**。

**服务端模组（DLL 插件）**——丢进：

```
Limbus Company\PortableLethe\server\plugins\
    limto-schemacraft\                 ← 想分类就建子目录，扫描是递归的
      OpenLethe.LimtoSchemaCraft.dll
      LimtoSchemaCraft.Core.dll        ← 插件自己的私有依赖，放旁边即可
```

- 宿主递归扫描**所有** `*.dll`，把其中实现 `OpenLethe.Plugins.IPlugin` 的类型都实例化；**不需要清单文件**，一个 dll 里可以有多个插件。
- 停用：在该子目录里放一个 `plugin.json`，内容写 `{"enabled": false}`，或把 dll 改名成 `*.dll.disabled`。

示例：[limto-schemacraft](https://github.com/HZBHZB1234/limto-schemacraft)
[LimtoChess-CheatMenu](https://github.com/EpxilomDelta/LimtoChess-CheatMenu)

## 开发者：构建与发布

```bat
:: 启动器（需要 MinGW gcc）
cd doorstop && build_mingw.bat

:: 托管核心 + preloader patcher
cd core && dotnet build PortableLethe.Patcher\PortableLethe.Patcher.csproj -c Release

:: 服务端包 / 框架包
powershell -File packaging\build-server.ps1 -Version 0.1.16
powershell -File packaging\build-pack.ps1  -Version 0.1.15

:: 社区版（两文件，发给 Lethe 社区）：BepInEx\patchers + BepInEx\plugins 各一个 DLL
powershell -File packaging\build-community.ps1 -Version 0.1.14

:: 一键发布（两仓各自版本号不同，用 -Version / -PackVersion 区分）
powershell -File packaging\release.ps1 -Version 0.1.16 -PackVersion 0.1.15 ^
    -ServerNotesFile packaging\notes\server-0.1.16.md ^
    -PackNotesFile packaging\notes\framework-0.1.15.md -SkipServer -SkipInterop
```

| 部分 | 位置 | 作用 |
|---|---|---|
| 启动器 | `doorstop/` | fork `NeighTools/UnityDoorstop`：启动页、设置页、注入闸门、自更新、i18n、存档面板窗口（原生 C） |
| 托管核心 | `core/PortableLethe.Core` | 选路、.NET 运行时、服务端更新、模组同步、起服健康检查 |
| 存档面板宿主 | `core/PortableLethe.Host` | 不开游戏也能跑服务端（设置页「存档面板」窗口用它），复用 `ServerRunner` 的全套启动逻辑 |
| 预加载挂钩 | `core/PortableLethe.Patcher` | BepInEx preloader patcher，在插件加载**之前**跑核心（新模组当次生效） |
| 请求改写 | `plugins/redirect` | 改写游戏发出的 HTTP 请求（服务器清单 / API / 资源都指向本机）；游戏内 Ctrl+9 打开面板 |
| 打包 / 测试 | `packaging/` `tools/` | 出包、发布；端到端与自更新真机验证脚本 |

### 社区版（第二种发行形态）

给 Lethe 社区发的版本**不是**这个框架包，而是两个文件：

```
BepInEx\patchers\PortableLethe.Patcher.dll    ← Core 源码编进同一程序集
BepInEx\plugins\PortableLethe.Redirect.dll
```

装进用户**已有的**标准 Lethe 私服客户端即可（不需要 `winhttp.dll`、启动页、自带 BepInEx 或 `dotnet\`），
把请求改到本机私服，从而保留「能装服务端模组」的价值。它**没有官服启动路径**（发行物里没有宿主），
也**不回源官方 CDN**：默认 `AssetFetchMode=private`，资源只走私服镜像，服务端不在该模式下启动时
客户端会拒绝进游戏。

- 构建：`powershell -File packaging\build-community.ps1 -Version 0.1.14`（`-p:Artifact=community` 是唯一的开关，
  默认仍是 framework，行为不变）；出包前 `tools\audit-egress.ps1` 是**闸门**，红则不打包。
- 设计与边界（含 Lethe 社区站逻辑的实测结论）：[`docs/10-社区版.md`](docs/10-社区版.md)
- 自查：`pwsh -File tools\audit-egress.ps1`（二进制里所有 http 字面量必须命中白名单）。


## 许可与免责

- 发布包中包含经过修改的 LGPL 组件（[UnityDoorstop](https://github.com/HZBHZB1234/UnityDoorstop)、[Il2CppInterop](https://github.com/HZBHZB1234/Il2CppInterop)），其对应源码均已公开在上述 fork 仓库中；再分发时请保留 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) 与源码链接。
- 运行时从 Lethe 云同步的模组（`Lethe.dll` 等）版权归其作者，不随本包分发。
- 仅用于单机 / 离线环境。请自行确认与游戏服务条款的关系，使用风险自负。
