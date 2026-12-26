# PortableLethe

## 安装

1. 把压缩包内的全部文件解压到游戏根目录（与 `LimbusCompany.exe` 同级）。
2. 从 Steam 启动游戏。
3. 启动页选择「原版进入」或「私服模式」。

- 首次启动私服时请保持联网，框架会按需下载服务端和运行时。首次生成 interop 程序集或游戏更新后重建可能需要数分钟，请勿重复启动。
- 托管映射在独立进程中使用框架自带的 .NET 6，准备时间较长时会显示启动进度。关闭进度窗口只会将它最小化。若准备失败，可在窗口中复制诊断或打开日志目录。
- 启动器配置在 `PortableLethe\launcher.json`，常用项可在启动页「设置」里修改；模组、服务端、日志与存档都在 `PortableLethe\` 下。
- 游戏更新后首次以 BepInEx 模式启动会自动重建 IL2CPP 导出映射并恢复 metadata。原版进入不触发这些步骤。日志位于 `PortableLethe\logs`，托管映射缓存位于 `PortableLethe\state\mapping`。
- 游戏内按 `Ctrl+9`（或启动页「设置」→「存档面板」）可打开本机存档编辑器。
- 请勿删除 `winhttp.dll`、`doorstop_config.ini`、`dotnet\`、`BepInEx\`、`PortableLethe\`。
- 卸载：启动页「设置」→「卸载框架并清除数据」。

## 安装模组

### 私服模组（客户端插件）

把模组 DLL 放进：

```
BepInEx\plugins\
```

- `Lethe.dll` 等常用模组由框架自动同步（`launcher.json` 的 `Mods` / `RequiredMods`）。
- 更新策略在启动页「设置」→「模组」里切换：自动 / 保持持有 / 不追踪；`Lethe.dll` 是必需模组，只能选自动或保持持有。
- `PortableLethe.Redirect.dll` 是框架自带的请求改写插件，不要删除。

### 服务端模组（DLL 插件）

把模组 DLL 连同私有依赖放进：

```
PortableLethe\server\plugins\
```

- 可按需建子目录，目录会被递归扫描；所有 `*.dll` 中实现 `OpenLethe.Plugins.IPlugin` 的类型都会被加载，不需要清单文件。
- 停用某个目录：在该目录放 `plugin.json`，内容写 `{"enabled": false}`；或把 DLL 改名为 `*.dll.disabled`。
- 修改后重开游戏生效；框架更新服务端时会保留 `plugins\` 目录。
