# FaustLauncher 接入 PortableLethe 的 IL2CPP 就绪事件

请在 **首次调用 IL2CPP 之前** 等待游戏进程发出的就绪事件。最稳妥的拦截点是加载依赖 IL2CPP 的原生插件之前。只需改 FaustLauncher 和仓库内的 WarpHook，就能覆盖下文列出的自动启动路径。汉化、字体等启动前任务保持原来的顺序。

## 为什么要等

PortableLethe 0.1.17 在真实 `il2cpp_init` 执行前显示模式选择页。合入 [UnityDoorstop #3](https://github.com/HZBHZB1234/UnityDoorstop/pull/3) 后，只有最外层初始化成功返回才会显示页面。这消除了用户长时间停留在页面时原生域尚未初始化的问题。

`GameAssembly.dll` 加载与初始化完成之间仍有时间差。显示选择页时，用户还可以取消启动，混淆导出映射和托管引导也尚未执行。外部插件应继续等待本次进程的 `ready` 事件。

四份启动崩溃转储均指向 `il2cpp_domain_get()` 内部的空指针访问。三次来自镜像幻化的 `SinnersNative-v64.dll`，一次来自 `WarpHost_1.0.31.dll`。当时均未加载 CoreCLR。该游戏构建会在查询域时尝试创建域，甚至会在初始化完成前写入非空域指针。不能用固定延时、模块出现、域指针非空或试调 `domain_get()` 判断就绪。ZylarMulti 也有独立的提前 attach 路径，尚未证实它单独引发了这四次崩溃。

## Windows 协议 v1

随框架包分发的 `winhttp.dll` 在 Doorstop 启用后创建一个手动重置事件，初始无信号。**同一 Windows 会话内**，以游戏进程信息构造区分大小写的名称。

~~~text
Local\PortableLethe.Ready.v1.<pid>.<created>
~~~

- `pid` 为游戏 PID 的十进制表示，不补零。
- `created` 为 `GetProcessTimes` 返回的创建时间 `FILETIME` 原始值。高、低 DWORD 各用 8 位小写十六进制表示，高位在前。共 16 位，无 `0x`。不要转成浮点秒或本地时间。
- 最外层真实 init 返回 `1` 后才选择模式。页面打开期间事件一直为 `pending`。原版在选择完成后置位。官服模组和私服还会等待 Doorstop 的同步托管引导调用返回。事件表示 IL2CPP 已初始化，不保证 BepInEx、某个插件、游戏场景或网络已就绪。插件自己的后续检查仍需保留。
- 取消选择、进程提前退出、真实 init 失败都不会置位。事件在游戏进程存活期间保持有信号，支持多个读者和晚启动的读者。读者只用 `OpenEventW(SYNCHRONIZE, FALSE, name)` 打开，禁止创建、重置或置位。结束等待后关闭读者自己的句柄。

### 如何区分未安装与尚未启动

先查目标 **游戏 exe 所在目录**，同时尝试打开当前进程对应的事件。不要依赖 Faust 的工作目录。新框架包在 `doorstop_config.ini` 中声明以下字段。

~~~ini
[PortableLethe]
il2cpp_ready = event-v1
~~~

旧配置可用 `[General]` 的 `target_assembly` 指向 `BepInEx\core\PortableLethe.Shim.dll` 辅助识别。检查 `enabled`、实际代理 DLL 和 Shim 是否存在，注意大小写、路径分隔符和 UTF-8 BOM。仅凭通用的 `winhttp.dll` 或 BepInEx 目录无法判定安装了 PortableLethe。

| 观察结果 | 建议行为 |
| --- | --- |
| 本次事件存在且已置位，游戏仍是同一个进程 | 允许进入原有模块检查、延迟和加载流程 |
| 事件存在但未置位 | 继续等，禁止调用任何 IL2CPP 接口 |
| 已识别启用的 PortableLethe，事件尚不存在 | 启动早期可能尚未建事件，继续等。旧版无事件时提示更新或跳过本次依赖 IL2CPP 的插件 |
| 无法确认进程身份、访问被拒绝、等待失败或协议未知 | 记录原因并暂停或跳过本次加载，超时也不能放行 |
| 已确认未安装或明确禁用，且当前进程无事件 | 沿用 Faust 原流程 |
| 游戏退出、取消启动或插件卸载 | 取消等待，清理句柄和回调。Steam 重启时重新获取 PID 与创建时间 |

缺少事件本身不能证明游戏已就绪。若需要定位问题，查看 `PortableLethe\logs\doorstop_<小写十六进制PID>.log` 中的 `PortableLethe ready v1: pending` 和 `signaled`。日志供排查使用，旧日志可能对应已退出的同 PID 进程。`GATE fired` 记录某次原生调用返回，可能来自内层调用，也可能早于用户选择模式。

### Python 非阻塞读取示例

传入同一次 `OpenProcess` 获得的游戏进程句柄，权限为 `PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE`。调用者负责关闭进程句柄。每次只查询一次，适合由已有后台轮询调用。`absent` 必须结合上表处理，`OSError` 也不能当成就绪。

~~~python
import ctypes as ct
from ctypes import wintypes as wt

k32 = ct.WinDLL("kernel32", use_last_error=True)
k32.GetProcessTimes.argtypes = [wt.HANDLE] + [ct.POINTER(wt.FILETIME)] * 4
k32.GetProcessId.argtypes = [wt.HANDLE]
k32.GetProcessId.restype = wt.DWORD
k32.OpenEventW.argtypes = [wt.DWORD, wt.BOOL, wt.LPCWSTR]
k32.OpenEventW.restype = wt.HANDLE
k32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
k32.WaitForSingleObject.restype = wt.DWORD
k32.CloseHandle.argtypes = [wt.HANDLE]

def portablelethe_state(process):
    pid = k32.GetProcessId(process)
    times = [wt.FILETIME() for _ in range(4)]
    if not pid or not k32.GetProcessTimes(process, *(ct.byref(t) for t in times)):
        raise ct.WinError(ct.get_last_error())
    created = (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime
    name = f"Local\\PortableLethe.Ready.v1.{pid}.{created:016x}"
    event = k32.OpenEventW(0x00100000, False, name)  # SYNCHRONIZE
    if not event:
        if ct.get_last_error() != 2:  # ERROR_FILE_NOT_FOUND
            raise ct.WinError(ct.get_last_error())
        state = "absent"
    else:
        try:
            result = k32.WaitForSingleObject(event, 0)
            if result not in (0, 258):  # WAIT_OBJECT_0, WAIT_TIMEOUT
                raise ct.WinError(ct.get_last_error())
            state = "ready" if result == 0 else "pending"
        finally:
            k32.CloseHandle(event)
    alive = k32.WaitForSingleObject(process, 0)
    if alive not in (0, 258):
        raise ct.WinError(ct.get_last_error())
    return "exited" if alive == 0 else state
~~~

## FaustLauncher 建议改动

以下路径相对于 `f0lkskill/FaustLauncher` 的 `841dac1`，对应 WarpHook 1.0.31。建议用同一份检查逻辑，并确保独立的成就进程和插件宿主也能导入它。

| 拦截位置 | 需要覆盖的路径 |
| --- | --- |
| `addons/WarpHook/warphook/base.py` | 保留原始 PID 查询供游戏存活检测、防重复启动和进程交接使用。插件侧 `find_game_pid` 只返回已允许加载的 PID。让 `wait_for_game` 区分“尚未启动”和“已启动，正在选择模式”。`inject_dll` 在实际加载前再次核对同一进程，防止调用者直接传入 PID 绕过等待。 |
| `addons/WarpHook/warphook/host.py`、`service.py` | `Host.inject_now`、Service 自动监视和手动加载都走上面的检查。`src/warp_ready.c` 已经在检查程序集之前调用 `domain_get()`，因此不能只在该调用之后加判断。 |
| `functions/achievement/warp_source.py` | 同时检查成就监测和 `run_host_keepalive`。关闭成就仍会启动保活子进程。保活退出判定使用原始进程状态。 |
| 镜像幻化 | 实测版本会自行轮询 `warphook.find_game_pid()`，再经 `warphook.inject_dll()` 加载自己的 DLL。上面的两处检查要同时生效，才能覆盖 Faust 已在后台、玩家从 Steam 启动的情况。 |
| `functions/base/game/game_launcher.py` | `_fire_addon_events` 发生在创建进程之前。用 `gamestart_owners[id(callback)]` 只暂存 ZylarMulti、PacketDump 等独立原生引擎的回调。`_launch_game_process` 成功后异步等待本次游戏就绪，再触发这些回调。启动失败则丢弃，避免在启动前同步等待造成死锁。 |
| `functions/extension/addon/addon_host.py`、`addon_utils.py` | 宿主交接的 `_fire_gamestart` 与 `AddonManager.run_game_start_event` 复用同一回调分发逻辑。按游戏实例和回调去重，交接时取消旧宿主的等待。执行前重新确认插件仍已启用、回调仍已注册。 |

不要在界面线程或持有全局加载锁时等待。模式选择可能超过现有的 120 或 300 秒超时，建议独立计时，允许用户随时退出。实际加载前复核 PID、创建时间与进程状态。完全绕过 WarpHook 和启动回调的第三方手动入口不在上述保护范围内，需要另外拦截或提示用户等游戏就绪再操作。

## 联调验收

1. 用带该事件的框架包和修改后的 Faust，分别测试仅 WarpHost、仅镜像幻化、仅 ZylarMulti、三者同开。每次启动新进程，在选择页停留至少 90 秒，再做一轮超过 300 秒的长等待。期间事件为 `pending`，相关原生 DLL 不应加载，也不应有提前 attach。
2. 分别选择原版、官服模组、私服。核对事件变为 `ready` 后，插件才开始工作。再测成就关闭时的保活进程、Faust 后台运行时由 Steam 启动、以及退出界面后的宿主交接。
3. 在选择页取消后立即重启，确认旧等待者退出、新实例重新等待。测试等待中卸载插件、旧版无事件、访问失败和未安装 PortableLethe 的环境。
4. 排查时记录游戏 PID、创建时间、最后一次等待状态、插件名与首次加载时间。以实际加载和功能是否正常为准，提交钩子配置的日志可能早于加载完成。

## 构建与验证范围

`event-v1` 在 UnityDoorstop 的 `bab3448` 中引入。[`ce03ac3`](https://github.com/HZBHZB1234/UnityDoorstop/commit/ce03ac30fe5dc601c11e521ea5206ccc025ad2ec) 同时包含初始化成功后显示选择页的改动。打包时请使用该提交或包含这些改动的后续版本构建 `winhttp.dll`。单独修改 INI 不会产生事件。

在 PortableLethe 仓库根目录执行以下命令即可离线验证。

~~~powershell
.\doorstop\build_mingw.bat
python tools/test_launch_ready.py --page
~~~

测试进程加载实际构建的 DLL，模拟普通 IL2CPP 入口、嵌套调用、重复调用和托管引导。默认 9 个用例覆盖三种模式的成功与失败、提前退出、禁用和预先创建事件。`--page` 另加 7 个用例，在独立 Windows 桌面上操作原生选择页，覆盖实际关闭窗口、初始化失败不弹窗和三种模式的就绪时序。无桌面权限时可省略 `--page` 运行基础用例。

测试不启动游戏。混淆入口、真实 BepInEx 引导和社区插件组合仍需按联调清单实测。
