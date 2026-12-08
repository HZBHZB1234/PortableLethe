PortableLethe 服务端 0.1.9（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

- **修：私服自带的物品会被一次发放抹掉**（用户反馈「无限量的模块没有正常发放」）
  - 真因：`11 = 脑啡肽模块 ×99999`、`2 = 免费狂气 ×1300` 原先只在 `LoadUserDataAll` 读取时插值，
    **从不写进存档**；一旦有任何写入方整列覆盖 `ItemList`（插件发奖、面板保存），这两行就永久消失。
    实测本机存档 `ItemList = [{"item_id":20051,"num":3}]`——正是图式构筑插件按 `RewardItemId=20051`
    结算后留下的，模块与狂气双双归零
  - 现在赠送量是**存档里真实存在的行**，由启动时的「锁定复位」保证不丢：新账号首次启动即写入并锁定
- **`/dashboard/items` 新增「锁定」列**：勾选的行会在服务端每次启动时恢复为填写的数量；未勾选的行完全
  以保存值为准（消耗/发放不会被复位）。默认只锁 `11` 与 `2`；想完全不给就取消勾选并删行
- **新增 `accounts.ItemLocks` 列**（TEXT，可空）：`NULL` = 从未初始化 → 启动时种入默认锁；
  `"[]"` = 玩家明确不要锁，不再种入；否则为该表。启动流程在迁移之后、对外服务之前执行，
  幂等且失败只记日志（`/health` 仍可用），日志一行 `Item locks: N locked (...), restored: ...`
  - 顺带修复存量坏档：老数据库升级后该列为 `NULL`，下次启动自动把 `11`/`2` 补回并锁定
- **`LoadUserDataAll` 不再插值默认物品**：删除「列为空则塞两行」的读时兜底。否则「把物品删空」会在
  下次登录凭空多出两行，与「只有锁才复位」的口径冲突
- **`/admin` 纯 HTML 兜底页同步**：物品表加 `lock` 复选框列，保存时与 `/dashboard` 写同一份锁
- **`POST /admin/account.json`**：`items` 每行接受可选的 `locked`（缺省 = 未锁；整列替换语义），
  `GET` 回显 `locked`
- 无鉴权、单用户、SQLite；静态数据不进包
- 必须与框架包 v0.1.10 及以后配套

## 同一版本追加：立绘本地解包（服务端）

- 新增 `AssetsTools.NET` 3.0.6 + `AssetsTools.NET.Texture`（含 StbImageSharp / StbImageWriteSharp，
  共 4 个 DLL / 0.39 MB）
- `GET /dashboard/art/{kind}/{id}?variant=normal|gacksung[&refresh=1]` 直接解码游戏自己的 sprite bundle：
  catalog key → Unity 缓存 `__data` → Texture2D → PNG，落盘 `<data>/art/` 后按文件返回
  - EGO：`Unit_EgoCG/<id>_cg.png`（回退 `_e_cg`）
  - 人格：`Unit_Info/<id>_<variant>_info.png`（回退 `_profile` / `_portrait` / `Unit_CG`）
  - 只读游戏文件；未知 id 或本机未下载过该 bundle → 404（面板据此回退镜像）
- 与在线站点核对：同构图同尺寸，站点那份是 256 色调色板（EGO PSNR 41.3 dB，人格 0.94/255 均差），
  本地解出的是 DXT5 原图
- 性能（167.6 MB 的 unit sprite 包，725 贴图）：开包 0.39 s，单张解码 0.09–0.55 s，缓存命中 59–139 ms
- 立绘来源可配置：`POST /dashboard/settings` 读、`/dashboard/settings/update` 写，取值
  `auto`（默认，本地优先→镜像）/ `local` / `mirror` / `off`；存 `<data>/settings.json`，
  环境变量 `ART_SOURCE` 可强制固定。面板顶栏「立绘」由开关改为四选项下拉
- 静态表提取改用 AssetsTools（替换服务端原先手写的 UnityFS/SerializedFile/TextAsset 裸读）：
  同一 bundle 实测 2273/2273 表齐全、2272 张字节一致，差异只是旧流程留的 1 张过期表 + 1 个重名副本；
  新实现还会删掉 bundle 已不再包含的表。手写解析保留为回退（`UseUnityData=false` 或库失败时）
- 单测：立绘 5 项（依赖链解析、PNG 魔数与尺寸、`Unit_Info` 选图、未知 id、命名规则）、
  静态表 1 项、设置读写 3 项；无游戏时自动跳过。全套 912 项仍是既有 15 个 MD 失败

