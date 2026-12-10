PortableLethe 框架包 **0.1.12**（形似 BepInExPack）。解压到游戏根目录即可。

必须与服务端 **v0.1.9** 配套（服务端包无需重装）。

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

### 实现要点（为什么不需要移动/改名任何文件）

BepInEx 的插件目录来自 `BepInEx.Paths.PluginPath`。本包的 preloader patcher
（`BepInEx\patchers\PortableLethe.Patcher.dll`）在 BepInEx 建立 chainloader **之前**执行，
它把该路径指向 `PortableLethe\official\` 并**回读校验**；随后 BepInEx 自己的插件发现
（首次场景切换时）就只会扫这一个目录。切不过去时**拒绝启动**（弹窗 + 退出），
绝不会"凑合"把私服模组加载进官服。

`PortableLethe\logs\official.log` 记录每次官服 + 模组启动的切目录结果与 dll 数量；
`BepInEx\LogOutput.log` 里有同一行 `BepInEx 插件目录已切换: ...\PortableLethe\official`。

### 其它

- `PortableLethe.Redirect` 插件多一道防御：若它出现在官服 + 模组进程里（例如被误拷进
  `official\`），只记一行日志、不做任何改写。
- 卸载确认框与使用说明明确列出 `PortableLethe\official\`（卸载会连它一起删）。
- 启动页 i18n 新增 `PAGE_BTN_OFFICIAL`、`PAGE_HINT_OFFICIAL` 两个键（覆盖文件可翻译）。

## 升级提示

- 0.1.9 起可在启动页一键更新；也可以直接覆盖解压。
- 覆盖安装不会动设置、存档、服务端包、静态数据、已装模组，也不会动 `PortableLethe\official\`
  里你自己放的 dll（升级只覆盖包内文件）。
- 服务端无需重装（仍是 0.1.9）。
- 不打算用官服模组的话，本版对你的行为与 0.1.11 完全一致。
