PortableLethe 服务端 **v0.1.5**（framework-dependent，需要 .NET 9 / ASP.NET Core 9 运行时）。

- 资产：`openlethe-server-0.1.5-win-x64.zip` — 17,756,804 B（16.9 MB）/ 81 条目
- 清单：`server-manifest.json`（框架按它自动更新，**必须叫这个名字并挂在本 release 上**）
- sha256：`04cca5e4f748d912b32b27ba96a250eba9162e8d7c585a6e7c2d4837020a79c6`

> ⚠️ **必须与框架包 `v0.1.8` 配套。** 服务端的资源路由是 `/portablelethe/aa/<原域名>/<原路径>`；
> 0.1.3 之前的旧服务端按 `<AssetCdnBase>/<原路径>` 回源，遇到 fmod / 本地化补丁清单会打错桶（404）。

框架会在启动私服时**按清单自动下载并安装到 `PortableLethe\server\0.1.5\`**，一般不需要手动解压。
手动安装：解压到 `PortableLethe\server\0.1.5\`，把 `PortableLethe\state\server.json` 写成
`{"Version":"0.1.5","Entry":"OpenLethe.Server.exe"}`。

## 本版包含什么（0.1.3 → 0.1.5 累积）

**改名与路由（0.1.3）**

- 项目更名 PortableLethe：程序集 `OpenLethe.*` / `PortableLethe.UnityData`，资源路由改为 `/portablelethe/aa/*`
  （旧 `/limbusprivate/aa/*` 已移除，与服务端 0.1.2 及更早不兼容）
- 账号数据库走 `DbPath`（框架传 `PortableLethe\data\openlethe.db`），不再落在版本目录里

**回源按原域名（0.1.4）**

- 首段白名单解析：只接受 `*.limbuscompanycdn.org`，显式域名回源 `https://<域名>/…`，其余当普通路径处理
- `assets.lethelc.site`（Lethe 镜像）映射回 `download.limbuscompanycdn.org`
- 修掉上游流生命周期：`Results.Stream` 的结果在 handler 返回后才写 body，原先 `using var res` 会在写 body 前关掉
  上游连接 → 500 `This method may not be called when another read operation is pending`；改由 `UpstreamBody`
  包装流持有并释放 `HttpResponseMessage` / `HttpRequestMessage` / `HttpClient`
- 实测：FMOD 补丁清单 403,413 B、本地化补丁清单 972,164 B、被改过的 bundle 5,523,447 B（sha 与直连一致）

**catalog 与官服一致（0.1.5）**

- `catalog_S1.hash` / `catalog_S1.bin` 默认**整份从 CDN 转发**（与官服同一份字节），
  `AssetCatalogSource=bundled` 才回放 Steam 内置副本；CDN 取不到时自动退回内置副本并记 warn
- 原因：同一个 build id 下，Steam 内置 catalog 与 CDN catalog 有 12 个 bundle 的内容哈希不同（合计 585 MB）。
  用内置副本应答会让客户端认为这些 bundle 从未下载过 → 登录弹「下载游戏数据（约 500 MB）」。
  官服走 CDN catalog 差量为 0，所以私服也走 CDN
- 实测：转发后 `catalog_S1.bin` 6,206,911 B、sha16 `E87E8A0E6C1D9818`（= CDN 原件）；
  故意打错桶时返回内置副本 6,205,218 B、sha16 `2DFB73AC710CBC72` 并记两条 warn

## 其它

- 无鉴权、单用户、SQLite；DLL 插件宿主（`OpenLethe.PluginHost`）
- 静态数据不进包：启动时从本机游戏缓存 / `LimbusCompany_Data` 解析（`Localize/en` 也从游戏目录拷入）
- 只绑本机回环，端口由框架挑选空闲端口后通过 `Lethe.cfg` 下发给插件
- 15 项 Mirror Dungeon 金样本测试与上游干净克隆结果一致（非本次引入）
