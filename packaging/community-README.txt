PortableLethe 社区版 {version}
==============================

这个包里只有两个文件：

    BepInEx\patchers\PortableLethe.Patcher.dll   启动前流程：确认资源策略、起本地私服、把 Lethe 指向 127.0.0.1
    BepInEx\plugins\PortableLethe.Redirect.dll   进程内改写：把游戏的服务器/资源请求改到本机私服

安装：解压到游戏根目录（与 LimbusCompany.exe 同级），覆盖同名文件即可。
      前提是这台机器已经能跑 Lethe 私服客户端（BepInEx 6 IL2CPP 已就位、Lethe.dll 已在 plugins 里）。

卸载：删掉上面这两个文件。

它不会做的事（都能自己验证）：

  * 不启动官服。包里没有 winhttp.dll、没有启动页、没有 dotnet 运行时，也没有「原版进入」这条路径。
  * 不回源官方 CDN。资源只走本机私服 → 私服镜像（默认 https://assets.lethelc.site）。
    社区版默认 AssetFetchMode=private；服务端若不在这个模式下启动，客户端会拒绝进游戏。
  * 不同步模组。Lethe.dll 等模组由你自己的客户端维护，本产品不下载、不替换任何模组。
  * 不改写官服以外的目标。未知主机一律阻断。

验证一：二进制里没有官方地址

    pwsh -File tools\audit-egress.ps1

    输出 AUDIT PASSED 即通过（脚本会列出两个 DLL 里所有 http 字面量，以及可用的白名单）。

验证二：服务端的资源模式

    私服运行时打开 http://127.0.0.1:<端口>/portablelethe/info

    期望 "assetMode":"private"、"officialFallback":false，
    assetUpstream 是私服镜像（例如 https://assets.lethelc.site），而不是 limbuscompanycdn.org。

已知边界：私服镜像目前只搬了 Addressables 那棵树（/s<构建号>/），
两个补丁清单（FmodPatchInfo.json / LocalizePatchInfo.json）不在镜像里。
把它们放进 PortableLethe\state\aacache\files\<构建目录>\ 即可本地应答，
或者用 launcher.json 的 AssetCdnMap 给这两个桶单独指定镜像。
