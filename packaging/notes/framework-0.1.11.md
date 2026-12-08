PortableLethe 框架包 **0.1.11**（形似 BepInExPack）。解压到游戏根目录即可。

必须与服务端 **v0.1.9** 配套（服务端包无需重装）。

## 本版新增

### 修 Win11 24H2「启动器更新读不到清单」(issue #1)

- `winhttp.dll` 导出表补齐到 **96 个**（WinHttp* 72 个）。旧包是 87 个，缺的 9 个都是
  WinHttp 的代理入口：`WinHttpAddRequestHeadersEx`、`WinHttpCreateProxyList`、
  `WinHttpCreateProxyManager`、`WinHttpCreateProxyResult`、
  `WinHttpCreateUiCompatibleProxyString`、`WinHttpRefreshProxySettings`、
  `WinHttpResolverGetProxyForUrl`、`WinHttpSetProxySettingsPerUser`、
  `WinHttpSetSecureLegacyServersAppCompat`。新版 `wininet.dll` 按名字解析这些入口，
  缺一个启动器更新就整条失败。
- 启动日志里的 `系统 winhttp 缺少新代理入口` 应为 0 条。

### 断网也能进游戏（redirect 插件 0.3.0）

- 新增 `ReachabilityPatch`：把 `Application.get_internetReachability` 改为
  `ReachableViaLocalAreaNetwork`（`ForceLocalReachability` 默认开）。客户端原本把
  `NotReachable` 当硬失败（不可取消的「网络状态不稳定」）。
- `LetheCdnPasswordPatch` 在目标方法缺失时告警，Lethe 换版本后不再静默失效。
- 资源选路：`cdn → 客户端自己的 catalog → Steam 内置`，`local` 可跳过 CDN。

### 界面与多语言

- 语言判定改为按 locale 名，`zh-TW` / `zh-HK` 能落到繁体表；日/韩系统用覆盖文件。
- 启动页、设置页命中测试改用 PtInRect，DPI 缩放统一，高 DPI 下按钮不再错位。
- 设置页对话框适配屏幕高度，去掉重复的关闭按钮。

### 启动器自更新更稳

- 更新应用助手重写：状态文件写合法 JSON，进程退出后覆盖，失败可回滚。
- 清单优先、按证据下载：先核对 `framework-manifest.json` 的 sha256 与大小，命中才下 zip；
  支持 256 KB 探测与 416 续传。

### 其它

- 服务端选路：manifest 先、出口探测只在真要下载时做；catalog 60 s / 小文件 20 s 预算。
- core：LZ4 解压改用 K4os，目录版本布局校验，静态表原子写，日志分级。
- 打包：`framework-manifest.json` 作为 release 资产，启动器按它判断是否更新。

## 升级提示

- 0.1.9 起可在启动页一键更新；也可以直接覆盖解压。
- 覆盖安装不会动设置、存档、服务端包、静态数据与已装模组。
- 服务端无需重装（仍是 0.1.9）。
