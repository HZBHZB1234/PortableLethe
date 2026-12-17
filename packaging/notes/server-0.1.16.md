服务端 v0.1.16（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）

必须与框架包 **v0.1.14** 及以后配套。本版无接口破坏，纯服务端修复。

## 修复：镜牢事件 / 关底 / 极限模式 / 隐藏 BOSS 奖励拿不到 E.G.O 礼物

根因在静态数据抽取布局：`static_s1_0_assets_all_*.bundle` 里的 TextAsset 只有裸文件名
（`m_Name`），旧抽取器把全部表平铺写到 `StaticData/static-data/<文件名>.json`。服务端读取
走的是上游目录布局 `StaticData/static-data/<表>/<文件>.json`，文件名不以表名开头的表因此
整表读不到：

- `battle-mirrordungeon` 0/24（关底 / 极限模式 / 隐藏 BOSS 奖励）
- `abnormality-event` 0/47（镜牢事件选项与奖励）
- `battle-ab` 0/20
- 部分缺失：`abnormality-unit` 49/69、`abnormality-part` 49/68、`skill` 87/149

表目录一直在 Addressables catalog 的 key 里（`Assets/Resources_moved/StaticData/static-data/<表>/<文件>.json`，
2319 个 key / 2317 个不同文件名 / 181 个表目录，含 `RPGSystem/Common` 这类多级目录，以及
`mission` 与 `event-mission` 同名的两份文件）：

- `PortableLethe.UnityData.StaticDataFolders` 从 catalog 还原「文件名 → 表目录」映射；两个
  抽取器（AssetsTools 主路径与 UnityData 回退）都按该目录写出 `<表>/<文件>.json`，catalog
  里没有的名字才平铺到根。同名跨目录的两份（`event-walpu10-mission.json`、
  `event-cultivation-mission-BokGak.json`）两个目录都写。
- 抽取结束递归清理旧布局遗留文件（平铺在根上的 2000+ 文件、已迁走的表）；本版起目录与上游
  仓库 / 测试夹具一致。`StaticData.cs` 没有新增任何目录映射兜底。
- `StaticDataBootstrap` 标记新增 `Layout: "folders"`，已安装的旧实例下次启动自动重抽一次；
  安装目录同步改为按相对路径去重（`mission` 与 `event-mission` 不再互相顶掉）。

## 修复：起始增益 / 隐藏奖励协议对齐实机

- 完美可能（109/209/309）：关键字礼物弹窗 `rt` 改为 `GetStartBuffEgogift`（`se=1/2/3`、
  `sh=3`、池恰为 3 个随机同关键字三级候选）；Vestige 与弹窗改在 1 层 `SelectThemeFloor`
  响应下发（`AcquireStart` 的 `rre` 与实机一致为空），顺序 `[GetStartBuffEgogift, GetEgogift]`。
- `AcquireRewardEgoGiftsMirrorDungeon` 读取 `isStartBufEgoGift` / `isOrigin`，按客户端声明的
  弹窗类型只消费对应 `rt` 的弹窗，另一种弹窗保留待领。
- 新增 `POST /api/RefreshMirrorDungeonStartBuffEgoGiftByStarlight`：重掷 1 层起始增益礼物
  弹窗，按 `starlightInfo.startBuffEgoGiftRefreshDefaultPoint`（10）扣入 `slinfo.segr`
  （0 → -10），已发 Vestige 不重复。
- 隐藏 BOSS（e==15）`rre` 改为 `[GetConfirmedEgogiftOnWinBattle(pool=[礼物]), GetBattleRewardCase, ReviveAll(se=0, sh=0, pool=[0])]`；高难异常战斗（e==14）的确认弹窗池改为实际
  落袋的 id（重复礼物转 Vestige 后的 999x），不再是 raw `rewardList` id。

## 测试

- 新增 / 更新：目录布局抽取断言（`battle-mirrordungeon` ≥24、`abnormality-event` 47、
  `battle-ab` 20、`mission`/`event-mission` 同名双写、顶层 `static-data-info.json`）、目录读取
  测试、起始增益 rt / 3 候选 / 时序测试、`isStartBufEgoGift` 与刷新接口 handler 测试、
  隐藏 BOSS 与 e==14 `rre` 断言。
- 定向测试（`StaticData*` / `MdRulesStartBuffTests` / `MdRulesRewardEngineTests` /
  `MdRulesRewardResolutionTests` / `MirrorDungeonShopHandlerTests`）：包含 5 项新增用例全部通过。
- 全量：1013 项，996 通过 / 17 失败。17 项均为既有金样本失败：docs/09 已归因的 15 项 MD 旧
  样本（500 成本开局 / 旧槽位 / 旧 dungeonId / 赛季 7 录像）＋ 2 项静态数据计数滞后
  （`BossRaidHandlerTests.GetStates_FreshAccount_State0` 4 vs 5、
  `LoadUserDataAllTests.LoadUserDataAll_ReturnsDefaults_AndUpdatedPayload` 6 vs 7），均不在
  本次改动路径上。

## 与框架包配套

必须与 PortableLethe 框架包 **v0.1.14** 及以后配套；本版与 0.1.14 无接口差异，框架包无需更新。
