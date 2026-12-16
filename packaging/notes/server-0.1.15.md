服务端 v0.1.15（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）

必须与框架包 **v0.1.14** 及以后配套。本版无接口变化，纯服务端修复。

## 修复：镜牢 MD8 商店空槽、礼物图鉴不全、关键词刷新无匹配

感谢 @MicroWearld 在 [PortableLethe#2](https://github.com/HZBHZB1234/PortableLethe/issues/2) 中提供的完整复现与定位：

- **赛季表写死 md7**：`MdShopTable`、`MdUpgradePersonalityCost`、`MdEnemyBuffPool`、
  `MdConstraints`、`MdExitRewardTable` 原先固定读 `mirrordungeon-07-extreme.json` /
  `mirrordungeon-constraint-07.json`。客户端进入新赛季后会删掉旧赛季文件，MD8 下这些读取
  全部为空 → 商店没有礼物/技能槽、买血与换编队免费、楼层约束与出口奖励为空。
  现在 `SeasonTables` 按 `StartRunRules.CurrentDungeonId` 解析赛季文件，取不到时回退到
  抽取目录里最新的赛季。
- **平铺布局下礼物表只读到 54/476**：`ego-gift-mirrordungeon2..8` 这类无分隔符文件名
  被归到更短的 `ego-gift` 表，商店池和关键词刷新拿不到整族礼物。现在按文件名前缀读取
  整个礼物族，优先本赛季表，并排除过期的按章事件表（它们的无价格副本不再影响
  `GetById`）。图鉴接口返回本赛季掉落池（`egoGifts` + 仅高难排除的 `excludeEgoGifts`）
  + 5 种 Vestige 材料 + 账号上传内容：MD8 为 476 个礼物、9242 个 excluded。
- MD8 实测：礼物槽 4/7、技能槽 1/2、目标槽 0/1、买血 100×3、编队 100/3、关键词加价 75；
  Burst / Vibration 刷新能填满 5/9 个槽位并匹配到对应关键词礼物。

## 测试

- 新增 `MdSeasonDataTests`（7 项），钉住赛季文件选择、零售店数值、池中每个礼物可解析、
  图鉴集合与关键词抽取。
- 定向测试（`AssetUpstream` / `AssetProxy` / `MdSeasonData`）：32/32 通过。
- 全量：993 通过 / 15 失败；15 项均为改动前就存在的 MD 旧金样本失败（假设 MD8 之前的
  500 成本开局），已在未改动的工作树上复核。

## 与框架包配套

必须与 PortableLethe 框架包 **v0.1.14** 及以后配套；本版与 0.1.14 无接口差异。
