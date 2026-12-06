PortableLethe 服务端 0.1.6（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

- 插件加载改为 BepInEx 风格：`plugins\` 下**递归扫描 `*.dll`**，实例化其中每个
  `OpenLethe.Plugins.IPlugin`；**不再需要 `plugin.json`**（子目录只是整理用）
  - 一个 dll 里可以有多个插件；id 必须唯一（重复者跳过并记日志）
  - 停用：目录里放 `{"enabled": false}`，或把 dll 改名成 `*.dll.disabled`
  - 非托管 dll、没有 IPlugin 的私有依赖、加载失败、`ConfigureServices` 抛异常 → 记日志跳过，不致命
  - `OpenLethe.PluginHost.dll` 不许复制进插件目录（宿主契约只留一份，会被拒绝）
- 包内自带 `plugins\` 目录与说明；目录不存在时首次启动自动创建
- 加载日志：`logs\plugins\<dll 文件名>.log`；启动汇总行 `[plugin] N plugin(s) loaded from '<目录>' (M dll(s) scanned)`
- 无鉴权、单用户、SQLite；静态数据不进包，从本机 Unity 缓存解析
- 必须与框架包 v0.1.10 配套（框架侧改为平铺安装，升级保留 `plugins\` / `data\` / `logs\`）
