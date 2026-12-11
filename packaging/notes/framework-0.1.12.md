PortableLethe 框架包 **0.1.12**（形似 BepInExPack）。解压到游戏根目录即可。

必须与服务端 **v0.1.13** 及以后配套（服务端包由框架自动更新，也可手动覆盖）。

## 本版新增：官服 + 模组（原版客户端加 BepInEx 模组）

新增一个**官服专用模组目录**，以及启动页上的第三张卡片：

```
Limbus Company\PortableLethe\official\    ← 把只给官服用、私服不需要的 .dll 放这里
```

- **卡片按需出现**：`PortableLethe\official\` 里没有 `.dll` 时，启动页仍是原来的
  「原版进入 / 私服模式」两张卡；放进去之后才多出「官服 + 模组」。删掉 dll 卡片自动消失。
- **选了它**：加载 BepInEx（控制台照常弹出），但插件目录被切到 `PortableLethe\official\`，
  `BepInEx\plugins\` **完全不被扫描** —— `Lethe.dll`、`PortableLethe.Redirect.dll` 不可能被带进官服进程。
- **私服流水线整段跳过**：不起本地服务端、不装 .NET 运行时、不查服务端清单、不同步模组、
  不写 `Lethe.cfg`；存档仍在官服云端。
- **私服模式完全不变**：仍然只读 `BepInEx\plugins\`，永远不碰 `PortableLethe\official\`。
- 官服模组的 `.cfg` 与其它 BepInEx 模组一样生成在 `BepInEx\config\`（两模式共用）。

实现上不需要移动或改名任何文件：preloader patcher 在 BepInEx 建立 chainloader **之前**把
`BepInEx.Paths.PluginPath` 指向该目录并回读校验，切不过去就弹窗退出，绝不"凑合"把私服模组
加载进官服。`PortableLethe\logs\official.log` 记录每次切换结果。

## 存档面板：不开游戏也能改存档，游戏里一个热键

- 设置页第一行右侧的「存档面板」会开一个小窗口跑本地服务端并自动打开浏览器；**关掉窗口
  服务端就停**。
- 游戏正在跑时按 **Ctrl+9**（可在 `launcher.json` 的 `DashboardHotkey` 改，留空关闭）打开
  当前真正在用的端口。
- `PortableLethe\state\dashboard.url` 每次服务端就绪都会重写，双击即可打开面板。
- 面板窗口会显示服务端正在做哪一步慢操作（首次启动的 interop 生成、静态数据解包等）。

## 启动器修复：不再「每次进游戏都要求下载 ~283 MiB」

内置 catalog（`AssetCatalogSource=bundled`）点名的 bundle 在官方 CDN 上已被换名，永远下载
不完，客户端缓存也一直是空的。本版把该设置默认成 **cdn**，并把「仅本地」下的行为改成
`cdn` 而不是固化成 `bundled`；旧配置会一次性迁移。文案同步改为
「官方 CDN（与官服一致，推荐）」/「随游戏内置（旧清单，会误报更新）」。

## 其它

- 面板按键：修饰键改从 OS 读取，F1–F12 全部可识别（旧版默认 `ctrl+F8` 被当成垃圾丢弃）。
- 资产查找：新增按 key 片段定位 bundle、沿 location 依赖链解析 key（`UnityData`）；
  core 增加精确缓存查找与 server-purpose 透传（面板会话不再触发资源预取）。
- `PortableLethe.Redirect` 多一道防御：若它出现在官服 + 模组进程里（例如被误拷进
  `official\`），只记一行日志、不做任何改写。
- 卸载确认框与使用说明明确列出 `PortableLethe\official\`（卸载会连它一起删）。
- 启动页 i18n 新增 `PAGE_BTN_OFFICIAL`、`PAGE_HINT_OFFICIAL` 两个键（覆盖文件可翻译）。

## 升级提示

- 0.1.9 起可在启动页一键更新；也可以直接覆盖解压。
- 覆盖安装不会动设置、存档、服务端包、静态数据、已装模组，也不会动 `PortableLethe\official\`
  里你自己放的 dll（升级只覆盖包内文件）。
- 服务端会在下次启动时自动升到 0.1.13（修好「章节不全通」与「兑换码按钮」）。
- 不打算用官服模组的话，本版与 0.1.11 的差别只在面板与启动器修复。
