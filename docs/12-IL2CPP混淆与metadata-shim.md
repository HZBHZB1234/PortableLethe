# IL2CPP 导出名混淆与 metadata 自愈 shim

> 2026-12-24。游戏恢复加密 metadata、并混淆 IL2CPP 导出名后，PortableLethe 的启动链需要两层自愈。

## 组成

| 层 | 位置 | 职责 |
|---|---|---|
| 原生 | `doorstop/src/windows/il2cpp_scan.c`、`il2cpp_map.c`、`il2cpp_slots.h` | 扫描 UnityPlayer 的 export-resolver 拓扑，运行时恢复标准名 → 当前混淆名；不读取静态映射文件 |
| 原生 | `doorstop/src/windows/entrypoint.c` | 在 GameAssembly 映射时通过 `LdrRegisterDllNotification` 给混淆的 `il2cpp_init` 入口装闸门；闸门询问启动页后才启动 CoreCLR；安装 `kernelbase!GetProcAddress` 翻译 hook |
| 托管 | `core/PortableLethe.Shim/` | Doorstop 的直接目标程序集：校验/生成 `BepInEx/decrypted-metadata.dat`，缓存命中即跳过，然后转发到真正的 `BepInEx.Unity.IL2CPP.Doorstop.Entrypoint.Start` |
| 互操作 | `Il2CppInterop.Runtime` | `Il2CppExportResolver` 读取 game root 的 `il2cpp_mappings.txt`（原生层的输出），把标准 `il2cpp_*` 名解析成当前构建的混淆导出名 |

## 启动顺序

```text
winhttp.dll (PortableLethe doorstop)
  └─ 启动页（原版 / 官服+模组 / 私服）
       ├─ 原版：不扫描、不写映射、不启动 CoreCLR
       └─ 官服+模组 / 私服
            └─ GameAssembly 映射 → 闸门装到混淆 il2cpp_init
                 └─ 引擎调用 il2cpp_init
                      ├─ 启动页选择（只询问一次）
                      ├─ 调用真实 il2cpp_init
                      ├─ 全量自解析 + 写 il2cpp_mappings.txt + GetProcAddress hook
                      └─ CoreCLR → PortableLethe.Shim
                           ├─ PortableLethe\logs\shim.log / metadata.log
                           ├─ BepInEx\decrypted-metadata.dat（按 GameAssembly 指纹缓存）
                           └─ BepInEx.Unity.IL2CPP → BepInEx 正常启动
```

要点：

- 扫描/写文件/安装 MinHook 都延迟到启动页选择之后，原版模式不留产物。
- `il2cpp_mappings.txt` 是运行时输出物；发版包不预置旧构建的映射。
- 解密 metadata 和导出名映射都不依赖网络。
- metadata 缓存键是 `GameAssembly.dll` 的大小、mtime 和 SHA-256；产物写入后做 sanity/version 校验。
- metadata 自愈失败时：有旧的、校验通过的 `BepInEx/decrypted-metadata.dat` 就带告警沿用；否则跳过 BepInEx 分支，不启动一个注定失败的 BepInEx，也不影响原版进入。

## 配置

- `PortableLethe/config/metadata.ini`（首次运行生成）：
  - `Enabled = true`
  - `Version = 39`
- `BepInEx/config/BepInEx.cfg` 的 `GlobalMetadataPath` 由打包脚本设为
  `{BepInEx}/decrypted-metadata.dat`。
- 日志/状态：
  - `PortableLethe/logs/shim.log`
  - `PortableLethe/logs/metadata.log`
  - `PortableLethe/logs/metadata-error.log`
  - `PortableLethe/state/metadata.json`

## 构建与测试

```powershell
# 原生 doorstop（MinGW，无 CRT）
cd doorstop
.\build_mingw.bat

# 托管 shim / 离线测试
cd ..
dotnet build core\PortableLethe.Shim\PortableLethe.Shim.csproj -c Release
dotnet run --project core\PortableLethe.Shim.Tests -c Release

# 原生映射恢复测试（在 doorstop 目录内编译；需当前游戏的 UnityPlayer.dll / GameAssembly.dll）
cd doorstop
gcc -O2 -o tests\il2cpp_scan_recovery.exe tests\il2cpp_scan_recovery.c `
  src\windows\wincrt.c src\windows\logger.c src\windows\util.c src\windows\limbus_str.c `
  -Isrc -Isrc/windows -Isrc/util -DUNICODE -DVERBOSE -std=gnu11 -nostdlib `
  -lgcc -lkernel32 -luser32 -lshell32 -lshlwapi '-Wl,-e,main'
```

> 正式构建走 `build_mingw.bat`。测试程序输出条数并校验无重复名。

Il2CppInterop 来自分支 `limbusprivate-unity6`，构建后把
`Il2CppInterop.Runtime.dll` 放到 `packaging/out/Il2CppInterop.Runtime.dll`。
`packaging/build-pack.ps1` 会复制 shim 与该 DLL，并排除游戏目录里遗留的
`LctaBoot.dll` 和旧 `Il2CppInterop.Runtime.dll`。
