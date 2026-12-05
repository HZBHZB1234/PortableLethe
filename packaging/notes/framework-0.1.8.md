PortableLethe 框架包 **v0.1.8**（形似 BepInExPack）：解压到游戏根目录即可，每次启动由启动页选择「原版 / 私服」。

- 资产：`PortableLethe-0.1.8-win-x64.zip` — 40,571,912 B（38.7 MB）/ 311 个文件
- sha256：`f43ae3ae50cf1340f82c642009ea46a58135237cee105fadd2a52635b6ac0a0f`
- 包内 `framework-manifest.json` 列出每个文件的 sha256，可逐项核对

> ⚠️ **必须与服务端 `v0.1.5` 配套。** 框架靠资源路由 `/portablelethe/aa/<原域名>/<原路径>` 取 bundle 与清单；
> 旧服务端会把域名当成路径、并用 Steam 内置 catalog 应答，结果是资源 404 + 凭空提示下载约 585 MB。

## 从 v0.1.5（旧名 `LimbusPrivate`）升级

本版是 **v0.1.5 之后第一次发布**，中间 0.1.6 → 0.1.14 全部累积在这里。0.1.10 起项目整体更名为 PortableLethe，
运行时目录、程序集、环境变量、资源路由全换新名，**不做旧名兼容**：

1. 直接解压覆盖游戏根目录（`winhttp.dll`、`BepInEx\`、`dotnet\` 会被更新）。
2. 旧的 `LimbusPrivate\` 目录不再被读取，确认无需要的东西后删掉。
3. **账号数据库需要手动搬一次**：新版的库在 `PortableLethe\data\openlethe.db`，自动迁移只认
   `PortableLethe\server\<版本>\data\openlethe.db`。要保留人物/进度，把旧目录里的
   `LimbusPrivate\server\<版本>\data\openlethe.db`（连同同目录 `-wal` / `-shm`）复制成
   `PortableLethe\data\openlethe.db`，**首次启动私服之前**完成。不搬就是从空库开始。
4. `PortableLethe\launcher.json` 首次启动自动生成；解析失败时会备份成 `launcher.json.bad-<时间戳>`，不会覆盖。

## 本版包含什么

**启动页与设置页（doorstop / `winhttp.dll`）**

- 标题即问题「选择本次启动模式」，去掉页脚；**Esc / 关窗 = 不开游戏直接退出**，不再回落原版，同时清掉上次残留的服务端进程
- 设置页改用 vendored yyjson 读写 `launcher.json`：一次解析 → 按键赋值 → 序列化 → 再解析校验 → 才落盘，
  未知键与顺序全保留；旧的 UTF-16LE（含 BOM）文件自动转 UTF-8；坏文件先备份 `.bad` 再用默认值
- 新增「服务端自动更新」开关、「资源清单来源」、「模组更新策略」子页、「卸载框架并清除数据…」
- 修掉上游 `get_module_path` 的 last-error 死循环、`LOG` 用字符数当字节数截断中文、`-Os` 下沉到 libc 的字节循环被
  GCC 改写成自调用导致的无限递归

**核心（`BepInEx\patchers\PortableLethe.Core.dll` + `.Patcher.dll`）**

- 服务端自动更新：清单 `{version,url,sha256,entry}`，`System.Version` 比较**只升不降**，清单更旧只记日志；
  `ServerUpdateMode=off` 时完全不联网（不检查、不下载）；坏文件不覆盖，安装失败回滚
- `launcher.json` 解析失败不再覆盖用户文件（备份 + 打印出错行号/原文/caret）
- 模组更新策略：`auto` / `hold`（已持有就不再请求）/ `untracked`（零请求），`Lethe.dll` 与 `RequiredMods`
  禁止 `untracked`；`RequiredMods` 缺失即拒绝启动（日志 + 置顶弹窗 + 退出码 3）
- 账号数据库移出版本目录（`PortableLethe\data\openlethe.db`），`CleanupOldVersions` 在旧库未迁移时不删目录
- 服务端进程绑定游戏的 job（`KILL_ON_JOB_CLOSE`），强杀游戏后服务端 2 秒内消失，修掉 `AppError_16`

**请求改写插件（`BepInEx\plugins\PortableLethe.Redirect.dll`）**

- API 请求改写为 `http://127.0.0.1:<实际端口>`，path + query 保留；端口来源
  `PORTABLELETHE_SERVER_ROOT` → `Lethe.cfg` → 默认 5180，与 Lethe 补丁共存且幂等
- CDN 请求改写为 `/portablelethe/aa/<原域名><原路径>`：**保留原域名**，`download.` / `downloadfmod.` /
  `downloadcommon.` 各自打到对应的桶（FMOD 补丁清单和本地化补丁清单不在主桶，打错就是 404 → 「网络状态不稳定」）
- 未知主机按 `BlockUnknownHosts` 阻断（`Abort` + 每主机一条日志），游戏进程零外网
- `/serverinfos?v=<客户端版本>` 本机化，不再依赖 GitHub raw

**资源层（服务端 + 插件配合，本版最大变化）**

- `catalog_S1.bin/.hash` 默认**按原样从 CDN 转发**（`AssetCatalogSource=cdn`），与官服同一份字节。
  用 Steam 内置 catalog 应答看起来"避免更新提示"，实际会让客户端认为 12 个 bundle（585 MB）从未下载过——
  官服差量 0、私服弹 585 MB 就是这么来的。CDN 取不到时自动退回内置副本并记 warn，不会 404 断登录
- `AssetBundleProxy`（默认开）：bundle 请求按 catalog 原地址出去，Unity 自己的下载缓存优先命中；
  本机缺失才由 `/portablelethe/aa/*` 按 32-hex 命中缓存或回源
- 修掉上游流生命周期 bug：`Results.Stream` 在 handler 返回后才写 body，原先 `using var res` 提前关掉上游连接 →
  500 `This method may not be called when another read operation is pending`
- 明确不碰 Steam 托管物：`{Addressables.RuntimePath}` 的 3 个本地 bundle 与内置 `catalog.bin` 都不产生 HTTP

## 校验与回滚

- 本机验收（见 `docs/01-实施进度.md` 0.1.6–0.1.14 各节）：资源层三态、catalog 对拍、fmod/本地化补丁清单逐项比对、
  `_fake/vercmp` 19/19、设置页渲染截图、doorstop freestanding/DLL 级冒烟
- 发布前对账：包内 `winhttp.dll` / `Core.dll` / `Patcher.dll` / `Redirect.dll` 与 HEAD 源码重新编译的产物**代码级一致**
  （仅 PE 时间戳、MVID、PDB 签名等易变字段不同），且与已部署文件哈希一致
- 回滚：框架层不做热更新，回退就重新解压上一个包（老版本的 `LimbusPrivate-*` 资产仍在旧 release 里）

## 已知限制

1. 必须经 Steam 启动游戏（直接跑 exe 会被 `SteamAPI_RestartAppIfNecessary` 以退出码 53 拒绝）
2. 首次启动要生成 `BepInEx\interop`（约 4–6 分钟），之后不再重复
3. 框架层不热更新：`BepInEx` / `doorstop` 的更新需要重新解压发布包
4. 必须配 `v0.1.5` 服务端；旧服务端/旧框架混搭会资源 404 并假提示下载
