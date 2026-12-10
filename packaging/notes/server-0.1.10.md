PortableLethe 服务端 0.1.10（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

## 主题：存档面板「立绘 = 本地解包」不再慢

用户反馈：面板切到「本地解包」后立绘出得很慢，E.G.O 页尤其明显。实测原因有四条，全部在这一版处理。

- **PNG 重编码占掉 70% 的时间，换成自己写的编码器**
  - 原实现 `DecodeTextureImage(..., Png, 100)`（stb_image_write）在 1024×1024 DXT5 的 E.G.O 立绘上要 **650 ms**；
    同一张图 `DecodeTextureRaw` 解码只要 15 ms，编码才是瓶颈
  - 新增 `Extraction/PngEncoder.cs`（8-bit RGBA、逐行 Up 滤波、zlib `Fastest`）：**75 ms**，
    慢编码器保留为回退（原始缓冲区与 `宽×高×4` 不符时，比如 3D/数组贴图）
  - 为什么不是 JPEG（110 ms 更快）：E.G.O 立绘是从圆角描边里抠出来的，**约 22% 像素有 alpha**，
    JPEG 没有 alpha 通道会把那圈画成黑色；改后 225 张图**逐像素与旧 PNG 完全一致**（PIL 比对），体积 +11%
- **缓存没有失效机制，游戏一更新就是全量旧图**
  - `data/art/<kind>/<id>_<variant>.png` 只按 id 命名，而前端**从不发** `refresh=1`；
    以前"看过哪张陈旧哪张"，加了预热就会变成"319 张全陈旧且无法手动刷新"
  - 新增 `Extraction/ArtCache.cs`：`.stamp` = 编码管线版本 + 两份 catalog（路径|大小|mtime），
    不一致就整体作废，**每个进程只校验一次**（一次 `FileInfo` 而已）
- **每张图都重开包、重扫，且并发只有 2**
  - `DecodeSlots` 仍是 2（缓存命中不受它限制）；真正的解法是**预热**
  - 新增 `Extraction/ArtPrewarm.cs`（`BackgroundService`）：启动 20 s 后（`ArtPrewarmDelaySeconds`，负值关闭）
    按面板自己的规则（`gacksungIllust`：id%100==1 取 `_normal_`，其余取 `_gacksung_`；EGO 恒 `_normal_`）
    把 197 张人格 + 122 张 E.G.O 解到磁盘
  - 单车道、`ThreadPriority.BelowNormal`（解码线程临时降级，游戏在跑时不能抢 CPU）、
    浏览器有请求在等（`DashboardArtwork.UserWaiting`）就每 200 ms 让一次；每 25 张记一行进度，
    支持日志里不会看起来像卡死
  - **两个坑已踩并修**：① `ExecuteAsync` 在第一个 `await` 之前是同步执行的，预热若立刻开工会把整个宿主
    （含 Kestrel）堵到第一张图解码完成——实测 `/health` 晚到 65 s；现在先 `await Task.Yield()`
    ② 只给"宿主服务自己的线程"降优先级没有意义（解码跑在线程池线程上）
- **前端 12 s 死线把慢图变成文字牌**
  - `ART_DEADLINE_MS` 12 s → 45 s（预热后的队列不再超时）；超时先换下一档 URL，
    `local` 模式再**重试一次**（带 `retry=` 查询串强制新请求，服务端忽略该参数）才落文字牌
- 顺带：解码成功但**落盘失败**（磁盘满）不再变成 500 —— 图片照发，下一次重新解码即可；
  缓存是优化，不是依赖

## 实测（本机 i5-1145G7 4C/8T，steam 安装 + Unity 缓存）

| 项 | 改前 | 改后 |
|---|---|---|
| 单张 E.G.O 立绘（编码前/后，同进程交替 A/B） | 650 ms | **75 ms** |
| 122 张 E.G.O 全解（单线程，同一代码路径） | 98.0 s / 均 837 ms | **31.1 s / 均 266 ms** |
| 197 + 122 张预热（单车道，BelowNormal） | — | **64–127 s**（随机器负载），317 张成功 / 5 张本机没有 / 0 失败 |
| 面板取图（预热后、keep-alive） | 250–850 ms | **6–25 ms**（0 次解码，全命中） |
| 缓存体积 | 225 张 186.8 MB | 同图 207.6 MB（+11%） |

## 其它

- 单测 +10：`PngEncoderTests`（往返像素/透明度/越界参数/上下行序）、`ArtCacheTests`（stamp 追踪安装目录
  catalog 与写时间、管线版本进 stamp、失效清除、二次校验不清、路径落在数据库目录、预热取图变体与面板一致）
- 全套 923 项：908 通过 / 15 失败，失败全部是既有 MD 用例（与 0.1.9 记录的 15 项一致）；新增项全绿
- 测试里 `ArtPrewarmDelaySeconds=-1`（`TestEnvironment`），CI 不会去解 320 张图
- 静态数据那套 `StaticDataBootstrap` 未改，仍是"指纹变化才解包"
- 必须与框架包 v0.1.11 及以后配套（无接口变化，纯服务端）
