# 计划：图式构筑（SchemaCraft / Limtochess）服务端插件

- 目标仓库：`E:\desktop\work\PortableLethe`（OpenLethe 服务端 + PortableLethe 框架）
- 参考来源：`E:\desktop\work\LimbusDecompile\SeedOfMirror-server`（分析文档 + 抓包语料/管线）、
  `il2csharp/out/limbus-live/live20261126`（反编译导出）
- 目标：**让玩家在本机私服里正常游玩「图式构筑」模式**（点横幅 → 起始构筑 → 掷骰/移动/战斗/
  卡包/休息/事件 → 区段 Boss → 最终 Boss → 领奖/记录），全程离线、无鉴权、单用户。
- 当前状态：**该模式在 OpenLethe 里完全不存在**（15 个路由 0 实现），客户端一旦调用即 404。

---

## 0. 已核实的事实（本次调查结论，带出处）

### 0.1 入口门槛大概率已经满足，不用改解锁逻辑

- 客户端 `Limtochess/LimtoEntranceDials.cs`：`RequireUnlock = true`、`UnlockCode = 110`。
- `Limtochess/LimtoEntranceBanner.cs:IsUnlocked()` → `UserDataManager._unlockCodeData.CheckUnlockStatus(110)`。
- `MainEvent_Limtochess.cs:IsValidEvent()` → `LimtoOnlineRun.HasStaticData && LimtoEntranceBanner.IsUnlocked()`。
- 服务端侧 `Handlers/LoadUserDataAll.cs:136` 的 `userUnlockCodeList = DefaultData.GetFormattedUserCodes()`，
  而 `Defaults/DefaultData.cs:55-57` 把 **`static-data/unlockcode/` 全表**都吐出来；
  `OpenLethe.Resources/StaticData/static-data/unlockcode/unlockcode-a1c10p3.json` 里**确实有 id=110**。
  ⇒ 私服的 `userUnlockCodeList` 天然包含 110。
- **结论**：入口应能点亮。仍列为 P1 的第一个验收点（真机点一下横幅确认），失败才需要动主体。

### 0.2 缺的就是 15 个 `/api/*LimtoChess*` 路由

| 事实 | 位置 |
|---|---|
| `StaticRoutes.cs` 注册 94 条静态路由，**0 条含 Limto** | `server/src/OpenLethe.Server/StaticRoutes.cs` |
| `packets/index.md`（客户端 200+ 端点契约表）**不含**任何 LimtoChess | `server/packets/index.md` |
| 未匹配 → 404 → 客户端 `LimtoOnlineRun.OnError` 置 `resync=true` 无限重拉 | 反编译 `LimtoOnlineRun.cs:2408-2417` |

### 0.3 packetId 这件事可以整条砍掉

`PacketRouting.PacketId` 恒为 `67`，注释明确「客户端从不读它的值」。所以
SeedOfMirror 那套「按构建注入 15 个 packetId、材料 15↔15 严格相等」的门禁**在本项目不需要**。

### 0.4 静态数据齐备（这是最大利好）

`server/src/OpenLethe.Resources/StaticData/static-data/` 下已有：

| 文件 | 内容（实测） |
|---|---|
| `schema-craft/schema-craft.json`（1 行，id=1） | `map{maxRetry:30, steps:["LAYOUT_SECTION_BANDS","ROOM_CONTENTS"], sectionBands{shapes 14 种, concepts 7 种带权重, minOverlap, maxMapWidth:20, maxMapHeight:11, mapAttempts:12, maxFailures:60, fallbackRoomTypes…}}`、`dice{type:UNIFORM_FACES, faces:[1,1,2,2,2,3,3,3], rollCountInSectionMax:30}`、`pack{generatorType:PACK_COST_WEIGHTED, maxGrade:6, tierFallbackOffsets}`、`start{minPersonalityCount:1, sync:1}`、`sanity`、`ego{unownedLevel, gradeOrder}`、`pass{eventId:58, weeklyExpLimitChanceId:10022, rewardLock}`、`universalShard`、`replaceShardRefund{rate:0.6}`、`startPersonalitySelect{autoSelectChanceId:10023}`、`hardshipTable{hpPct[5..15], dmgPct[10..30]}`、`sectionBossRewardList`(4)、`sectionClearRewardList`(1)、`temptationList`(1)、`restOptionList`(3)、`eliteRewardOptionList`(4)、`eventList`(11)、`finalBossList`(6)、`eliteEffectList`(13)、`rollPenaltyList`(5)、`skipPenaltyList`(10)、`identityDefenseConditions`(92)、`sinnerIds`(12)、`uiConfig` |
| `schema-craft-catalog/schema-craft-catalog.json` | `personalityList`(197：personalityId/cost/keywords/associations)、`packDefinitionList`(50：id/labelKind/desc/labelCode/gradeList)、`enemySetList`(15：roomType/sections/enemySetIds)、`egoIds`(117)、`baseEgoIds`(12)、`ownershipCheckEgoIds`(4) |
| `schema-craft-enemy-set` / `-synergy` / `-dials` / `-stage-script` / `-part-focus` / `-personal-cycle` | 敌人组、协同羁绊、dials、舞台脚本 |
| `battle-story/schema-craft-battle.json`、`event/schema-craft-mission-event.json` | 战斗与事件表 |

运行期由 `Extraction/StaticDataBootstrap` 从本机 Unity 缓存解出到 `STATIC_DATA_DIR`，插件用
`OpenLethe.Resources.StaticData.GetList<T>("static-data/schema-craft/")` 直接读。

### 0.5 抓包语料（12 个 op 的 1.120.1 现役构建证据）

`SeedOfMirror-server/.local/captures` 共 **2667** 份 run，其中 **412** 份含 `LimtoChess`；
当前游戏构建为 **1.120.1**，且 1.120.1 有完整局证据（含 `StartLimtoChess` 回包的整张地图 +
`run.state` 30 个字段、`EndLimtoChessBattle`、`SelectLimtoChessSectionBossReward`、
`GetLimtoChessReport`、`AcquireLimtoChessReward`）。示例：

- `20261126-111508-3d96ba07`（1.120.0，seq 14–153，整局 69 请求）
- `20261205-090348-13dfb508` / `20261205-102912-95ea6bf8` / `20261205-110050-176a1160`（1.120.1，含领奖）

回包信封与镜牢同构：`{serverInfo, state, updated, result, synchronized, packetId}`，
15 端点特有内容全部在 `result`；`GetLimtoChessInfo` 无进行中局时 `result` **不含 `run`**。

### 0.6 反编译 DTO 齐全

`il2csharp/out/limbus-live/live20261126/Assembly-CSharp/`：
- `Server/` 下 `ReqPacket_*` / `ResPacket_*` / `Http*Command` 共 15+15+16 个文件；
- `Server/LimtoChess*.cs` 全套 DTO（`MapData`/`Room`/`RoomLink`/`RunStateView`(30+ 字段)/
  `PendingChoice`/`VisionData`/`SinnerSlot`/`LastRoll`/`RewardOption`(10 类型)/`EventPick`/…）；
- `Limtochess/` 564 个文件（`LimtoOnlineRun`/`LimtoServerRunDriver`/`LimtoMapLogic`/…）。

关键字段（已抄录，直接作为 wire 契约）：

```
RunStateView: seed clientSeed status endedByWeeklyReset seq section currentRoomId visitedRoomIds
  rollCountInSection reserveRoll reserveRollUsedInSection lastRoll rerollChance rerollCountInBattle
  normalWinCount eliteWinCount bossWinCount universalShard isAutoSelect sinners pending currentBattle
  temptation gifts hardships choicePenalties rollPenalties finalBossKey bossChoice bossClearsAtStart
  bossStageUnlocked bossDeclined sectionBossOverrides sectionSetPoolKey sectionSetPoolSection
  sectionRerollChance stats startDate
Room: id section x y type enemySetId packGrade bonus eliteEffects eventStage
MapData: rooms links startRoomId sectionBossRoomIds sectionAreas
PendingChoice: kind roomId selectCount egoSelectCount packLabel cards roomPacks offerIndexes
  shownIndexes slotRerollCounts cardSlots giftIds rewardOptions universalShardUseCount eventId
  eventOptions eventPick
RoomType: START NORMAL ELITE REST TEMPTATION SECTION_BOSS FINAL_BOSS EMPTY EVENT
RunStatus: NONE0 EXPLORE1 MOVE_SELECT2 IN_BATTLE3 CHOICE4 END_CLEAR5 END_FAIL6 END_GIVE_UP7
ChoiceKind: PACK REST PACK_OFFER SECTION_BOSS_REWARD ELITE_REWARD EVENT
RewardOptionType: MP_RECOVER REROLL_CHANCE SYNC_UP FREE_ROLL GIFT_ENHANCE CHANGE_PERSONALITY
  NEW_PERSONALITY SHARD UNIVERSAL_SHARD SKIP
CardType: PERSONALITY EGO      EventPickKind: SINNER PERSONALITY EGO KEYWORD SWAP
```

---

## 1. 交付形态与架构

### 1.1 为什么做成 DLL 插件可行（且不动主体）

`server/src/OpenLethe.PluginHost/`：

- `IPlugin.ConfigureServices(services, cfg)` 在 `builder.Build()` **之前**跑 → 可注册自己的服务；
- `IPlugin.MapEndpoints(app)` 在 `Build()` **之后**、`app.Run()` 之前跑（`Program.cs` 里 `plugins.MapEndpoints(app)`
  是最后一步，注释写明「插件路由最后，不能遮蔽内建路由」）；
- 15 条 Limto 路由原本**不存在** → 插件是**纯新增**，不会触发同一 path+method 的 `AmbiguousMatchException`；
- 插件可用的宿主类型：`OpenLethe.Data.AppDbContext`（public，`AddDbContextPool` 已注册）、
  `OpenLethe.Data.Account`/`AccountStore`（public）、`OpenLethe.Resources.StaticData`（public）、
  `LocalUser`（public）；
- 当前账号：中间件写入 `ctx.Items["sub"]`（`LocalUserMiddleware.cs:19,24`），
  已解析的 `parameters` 在 `ctx.Items["packet.parameters"]`（`HandlerContext.ParamsItemKey`，值就是这串字面量；
  注意 `HandlerContext` 本身是 `internal`，插件**不能**调用它，要自己写账号解析）。
- 插件坏了不影响启动：`PluginLoader` 逐目录 try/catch，失败写 `logs/plugins/<id>.log` 后跳过。

### 1.2 程序集依赖策略

`PluginLoadContext.Load` 对 `OpenLethe.PluginHost` 及未知程序集返回 null → 交默认上下文解析。
因此插件：

- 引用 `OpenLethe.PluginHost`（`Private=false`，宿主唯一副本）；
- 引用 `OpenLethe.Data` / `OpenLethe.Resources` 时 `Private=false` + `ExcludeAssets="runtime"`，
  让宿主已加载的实例被共享（避免两套 `Account` 类型导致 EF 认不出实体）；
- **不**引用 `OpenLethe.Server`：Envelope/DTO 由插件自带（6 键信封 20 行代码），
  这样插件不会被主体内部重构带崩。

若发现宿主程序集解析有问题，退路是「插件完全自给」（自己读静态数据文件、自己 `Microsoft.Data.Sqlite`
开库），代价是重复一点代码。

### 1.3 目录结构（新增）

```
server/plugins/limto-schemacraft/           ← 部署时整个目录丢进 <服务端>\plugins\ 即可
  OpenLethe.LimtoSchemaCraft.csproj
  Plugin.cs                       IPlugin：注册服务 + MapEndpoints
  Wire/LimtoWire.cs               15 组 Req/Res DTO（字段名逐字照 Server/ReqPacket_*.cs）
  Wire/Envelope.cs                {serverInfo,state,updated,result,synchronized,packetId} 写出
  Static/StaticBundle.cs          schema-craft* 六张表的装载 + 索引 + 缺表降级
  Domain/RunState.cs              权威局状态（= RunStateView 存储形态 + 内部辅助字段）
  Domain/MapGen.cs                分段地图生成（sectionBands/concepts/房间内容）
  Domain/Dice.cs                  UNIFORM_FACES 抽样 + 可达房间
  Domain/Vision.cs                揭示/视野投影
  Domain/Choices.cs               pending 生成（PACK_OFFER/PACK/REST/EVENT/ELITE_REWARD/SECTION_BOSS_REWARD）
  Domain/Packs.cs                 50 个 packDefinition × labelKind → 卡包与卡牌
  Domain/Rewards.cs               区段 Boss 奖励/诱惑/碎片/领奖结算
  Domain/Levels.cs                等级 35+1×normal+2×elite+2×boss、出阵上限、MP 夹取
  Engine/Rules.cs                 纯函数裁定（无 IO，可单测）
  Store/RunStore.cs               data/limto/state.json 原子写 + 进程内锁
  Endpoints/*.cs                  15 个 MapPost
  tests/                          xunit：地图可重放、seq 不变量、pending 分派、结算公式
```

> 宿主现在按 BepInEx 语义加载：`plugins\` 下**递归扫 `*.dll`**，实例化其中每个 `IPlugin`。
> 没有 `plugin.json` 也行（子目录只是整理用）；`{"enabled": false}` 可停用整个目录。

### 1.4 状态与持久化

- 单用户单局：`<contentRoot>/data/limto/state.json`（`{ version, record, run }`），
  写临时文件 + `File.Move(overwrite)` 原子落盘；进程内 `SemaphoreSlim` 串行化。
- **不改 `accounts` 表结构**（否则要 EF migration）：奖励发放通过 EF 读改写 `Account.ItemList` /
  `Account.UserInfo`，一次性 `SaveChangesAsync`。
- 重启恢复：`GetLimtoChessInfo` 直接读磁盘状态即可（官方语义也是靠它 resync）。

---

## 2. 15 个端点与状态机（实现的靶子）

`seq` 是**局内单调序号**：请求 `seq` == 当前 `state.seq`；成功后 `state.seq += 1` 并在回包带回。

| # | 端点 | 读/写 | 前置状态 | 效果 | 回包 `result` |
|---|---|---|---|---|---|
| 1 | `GetLimtoChessInfo` | 读 | 任意 | 无（纯 resync） | `run?` + `record` + `startPersonalitySelect` + `autoSelectPreview` + `autoSelectChanceLeft` + `autoSelectBonusCount` + `bossClearList` |
| 2 | `RollLimtoChessAutoSelect` | 写 | 无局 | 扣抽卡次数，生成 4 人格 + deck | `autoSelectPreview` + `autoSelectChanceLeft` + `autoSelectBonusCount` |
| 3 | `StartLimtoChess` | 写 | 无局 | 建局：地图 + 起始编成 | `run{map,state,vision}` |
| 4 | `RollLimtoChessDice` | 写 | `EXPLORE` | 掷骰 → `MOVE_SELECT` | `state` + `revealedRooms` + `map` + `vision` |
| 5 | `MoveLimtoChessRoom` | 写 | `MOVE_SELECT` | 进房间 → `IN_BATTLE`/`CHOICE` | `state` + `map` + `vision` |
| 6 | `EndLimtoChessBattle` | 写 | `IN_BATTLE` | 结算胜负/MP/等级/计数 → `CHOICE`/`EXPLORE`/终态 | `state` |
| 7 | `SelectLimtoChessChoice` | 写 | `CHOICE` | `PACK_OFFER`/`PACK`/`REST`/`EVENT`/`ELITE_REWARD` | `state` + `map` + `vision`（+ 抓包可见的 `cards/rosterDrops/shardSyncUps/syncUps/swaps`） |
| 8 | `SelectLimtoChessSectionBossReward` | 写 | `CHOICE` 且 `pending.kind=SECTION_BOSS_REWARD` | 区段 Boss 奖励 | `state` |
| 9 | `SelectLimtoChessTemptation` | 写 | 有 `temptation` | 接受/拒绝诱惑 | `state` + `map` + `vision` |
| 10 | `UseLimtoChessUniversalShard` | 写 | 有 `universalShard>0` | 转指定罪人 | `state` |
| 11 | `RerollLimtoChessPack` | 写 | `PACK_OFFER` | 重抽展示位（耗 `rerollChance`） | `state` |
| 12 | `RerollLimtoChessPackCard` | 写 | `PACK` | 重抽单卡（`cardIndex=-1`=全部） | `state` |
| 13 | `GiveUpLimtoChess` | 写 | 任意进行中 | → `END_GIVE_UP` | `state` |
| 14 | `GetLimtoChessReport` | 读 | 终态 | 终局战报 | `damageList packList replaceHistoryList completionStage completionMaxSyncSinnerIds completionEgoCompleteSinnerIds completionSingleKeyword completionSingleKeywordCount packStats rewardPreview` |
| 15 | `AcquireLimtoChessReward` | 写 | 终态 | 领奖 + 写 record + 清局 | `status reachedSection rewardList record passExp autoSelectBonusCount` |

**状态流转**（`status`）：
`EXPLORE --roll--> MOVE_SELECT --move--> IN_BATTLE|CHOICE --end/select--> …`，
每段末尾 `SECTION_BOSS` → `SECTION_BOSS_REWARD` → 下一段；第 5 段后 `FINAL_BOSS` →
`END_CLEAR`/`END_FAIL`/`END_GIVE_UP` → Report → Acquire。

**pending.kind → 端点分派**（SeedOfMirror 事故点，务必一开始就写对）：
`SECTION_BOSS_REWARD` **必须**走端点 8，**不能**塞进 7（官方 59021「当前状态不可执行」）。

---

## 3. 保真度专章：如何匹配官方概率与地图生成

> 结论先行：**逐位复刻不可能；分布等价可达，且语料足够裁决。**
> 官方生成器不在客户端二进制里，但静态表把「具名算法 + 全部参数」都公开了 ——
> 这不是黑盒猜谜，是「拿到了参数表、缺实现」，再叠加 281 张真机地图做统计校准。

### 3.1 边界：什么能匹配，什么不能

**不能（已证）**

| 事项 | 证据 |
|---|---|
| 官方生成器代码 | `LAYOUT_SECTION_BANDS` / `ROOM_CONTENTS` / `PACK_COST_WEIGHTED` / `UNIFORM_FACES` 这些**具名算法 id 在整份反编译里零引用**（564 个 `Limtochess/*.cs` + 全 `Assembly-CSharp` 扫描）。它们只出现在静态表里 → 服务端专用步骤名。 |
| 客户端离线生成器 | `LimtoRunFactory.CreateNew(formation, seed, encounter, out error)` 只按**单个 encounter**（`LimtoEncounterSpec`）造 dev 局，不是 5 段 banded 地图。`LimtoRunStore` 的本地存档只服务 F10/F11 测试入口。 |
| `seed → 地图` 的函数 | 同一个 seed 不会出现两次（281 局 = 281 个不同跑法），无法反推 RNG 序列与抽号顺序。 |

**能（可精确到分布）**

1. **参数**：`map.steps`、`sectionBands.{shapes(14), concepts(7 带权重), minOverlap, maxMapWidth:20, maxMapHeight:11, nextSectionTries:8, mapAttempts:12, maxFailures:60, elite.preferredMinDepth, fallbackRoomTypes}`、`dice.{type,faces}`、`pack.{generatorType, maxGrade:6, tierFallbackOffsets}`、`restOptionList`/`sectionBossRewardList`/`eliteRewardOptionList`/`temptationList`/`eventList`/`finalBossList`/`eliteEffectList`/`rollPenaltyList`/`skipPenaltyList` 的**权重字段全部公开**。
2. **池与选择律**：`catalog.enemySetList`(15) / `packDefinitionList`(50) / `personalityList`(197, 带 cost) 就是官方用的池；语料可验证选择是否均匀。
3. **结构不变量**：段数、每段房间数支撑集、每段必有的房型、连通性与度上限 —— 可 100% 硬性保证。

### 3.2 语料够不够：已实测（281 张完整地图 / 9350 次掷骰）

`_analysis/limto_stats.py` 扫全 2669 份 run 的实测结果：

| 度量 | 样本 | 实测 | 可直接照抄 / 需校准 |
|---|---|---|---|
| 每段房间数 | 281/段 | s1∈{8,9,10}、s2∈{7,8,9}、s3∈{7,8,9,10}、s4/s5∈{7,8,9}，全图约 40 房 | 照抄支撑集 + 分布选变体 |
| 房型结构 | 281/段 | 每段恰 1 REST + 1 SECTION_BOSS（s5 换成 FINAL_BOSS）；START 仅 s1 一个；ELITE ≈15%；EVENT 5.4%→10.2%；TEMPTATION 仅 s3+ ≈6% | 照抄（强结构） |
| `enemySetId` | 1547+ | s1 NORMAL 恰好 6 个 id、近似均匀 281/262/258/253；s5 FINAL_BOSS `F1B02` 占 273/281 | **池 = `catalog.enemySetList`，均匀抽**；终局 Boss 走 `finalBossList.isDefault` |
| 连接度 | 11564 条边端 | 1:1838 / 2:7619 / 3:2070 / 4:37 | 度 ≤ 4、树 + 环 |
| x/y 跨度 | 281 | x 11–16、y 7–10 | 与 14 种 band 形状 × `minOverlap≥2` × 5 段自洽（自检式验证） |
| `packGrade` | 按段×房型 | 随段单调上移：s1 g1 主导 → s5 g3/g4 主导 | 需校准（`tierFallbackOffsets` 的解释） |
| `PACK_OFFER.offerIndexes` | 7087 | 长度**恒为 3** | 照抄 |
| `PACK.selectCount` | 9917 | ∈ {2 (7992), 3 (1925)} | 照抄 + EGO 槽拆分 |
| 精英效果频率 | 1401 | tough 211 / firststrike 162 / boss 154 / … / backer 27（13 种） | 需校准（受 `minSegment/maxSegment` 门控） |
| 战斗 | 6500 | 胜 5977 / 负 523（92%），retry 0–2，放弃 139 | 仅用于自检，不作为难度拟合 |
| 领奖 | 475 | `reachedSection` ∈ 1..6（6 = 最终 Boss 通关） | 照抄（含“第 6 段”语义） |

**旗舰反例：证明「照抄参数」必错**

`dice.faces = [1,1,2,2,2,3,3,3]`。若字面按面均匀索引，应得
`P(1)=37.5% / P(2)=37.5% / P(3)=25%`。
实测 **9350** 次 `lastRoll.value`：`25.2% / 37.9% / 36.9%`（95% CI ≈ ±0.9pp）——
与字面模型**显著不符**（1 少了约 12pp、3 多了约 12pp，像是存在「抬升/封顶」环节，或应按段/几何分层后才是**条件**分布）。

⇒ 两点结论：①「按参数表实现」不能直接得到官方分布，**校准这一步是必须的**；
② 语料量足够做这件事（n=9350 → 能分辨 1pp 级差异）。P0 必须把掷骰按
`section` / 剩余可达步数 / 是否带 `rollPenalty` 分层重算，再判定机制。

### 3.3 方法：四步闭环

**① 规范抄录（spec-exact）**
引擎只认「参数 + 具名算法 id」，一个数值都不写死（全部从 `schema-craft*` 读）。
产出 `docs/limto/generator-spec.md`：每个具名步骤的输入/输出/参数/约束/失败回退。

**② 离散假设枚举**
把表里没说明的自由选择穷举成**有限候选集**，每个候选 = 一个可跑变体。例如：
- `shapes[14]`：按段顺序取 / 按 `concepts` 权重随机配对 / 每段独立抽；
- `concepts`：决定「哪些格子成为房间」还是决定「房间如何布线（环/树/蛇）」；
- `minOverlap`：相邻段重叠格 / 任意相邻对最少共享节点；
- `tierFallbackOffsets`：品级回退顺序 vs 段-品级偏移表；
- `dice`：单一 8 面 / 8 面 + 抬升 / 分层条件抽。

**③ 语料裁决（统计检验，预注册阈值）**
- 类别量（房型、`enemySetId`、`packGrade`、`selectCount`、精英效果）→ 多项 χ² 检验；
- 数值量（房间数、度分布、bbox）→ KS / 置换检验；
- **map 级**：把每张图压成摘要向量（各段房间数、房型计数、度直方图、bbox、连通性），
  对「真机 281 张 vs 生成 N 张」做两样本置换检验；
- **预注册阈值**：所有类别量 p > 0.01；map 级置换 p > 0.05；
  21 个 `(段, 房间数)` 组合全部落在生成分布的 ±2σ 内；
- 在**通过阈值**的变体里选**假设最少**的那个（奥卡姆），避免为了 p 值乱加自由参数。

**④ 门禁化（让漂移可发现）**
- `docs/limto/calibration.json`：语料聚合结果（**数据，不是代码常量**）；
- `tools/limto-calibrate`：语料 → 统计表（本次脚本已跑通，见 `_analysis/limto_stats.py`）；
- `tools/limto-verify`：生成 N 次 → 与 calibration.json 对比 → 打印 PASS/FAIL 与差异项；
- 游戏更新（`auto_offset_pipeline` 已有 dump 流水线）后重跑两步即可知道哪项漂了。

### 3.4 保真度预算（按「玩家可感知 × 可验证」排序）

| 档 | 项目 | 处置 |
|---|---|---|
| **必做** | 每段房间数与房型配比、敌人池均匀性、`offerIndexes=3`、`selectCount` 2/3 与 EGO 槽、掷骰分布、区段 Boss 奖励选项池、精英效果频率 | 校准到阈值，`limto-verify` 门禁 |
| **尽力** | band 形状/概念选择策略、`packGrade` 段曲线、`skipPenalty`/`rollPenalty` 触发率、TEMPTATION/UNIVERSAL_SHARD 出现率 | 校准到「不可区分」，无法则退回结构自洽 |
| **不追求** | 像素级 x/y 布局、`seed→`图 可复现、稀有分支精确率（诱惑 11 次、碎片 17 次样本太薄） | 明确写「结构自洽 + 假设记录」，不拟合 |

> 明确弃用方案：**把抓包里的真机地图当样本库回放/抽取**。虽然能 100% 「像官方」，
> 但它会把抓包语料变成运行时输入，违反 PortableLethe「不随包分发游戏派生材料」的原则
> （也与 SeedOfMirror 的「业务代码不得依赖抓包贡献」同源）。地图必须**生成**，不能**分发**。

### 3.5 与阶段计划的挂接

- **P0** 增一步：跑 `limto-calibrate` 出基线统计（含掷骰分层分析），约 0.5 天。
- **P2** 拆两半：
  - `P2a` 布局 + 房间内容 + vision（spec-exact）；验收＝**结构不变量 100%**（连通、每段必有的房型、度 ≤4、Boss 可达、每段房间数落在观测支撑集）；
  - `P2b` 分布校准（房间数分布、房型配比、敌人池、`packGrade` 曲线）→ `limto-verify` PASS，+2~3 天。
- **P5** 拆两半：`P5a` 端点/交互闭环；`P5b` 卡包 grade 曲线与权重、`selectCount`/EGO 槽比例、奖励选项池 → `limto-verify` PASS，+1.5~2 天。
- 校准工具本身 +1.5 天。
- **校准合计约 +5~6.5 天**，即“分布等价”版总工期约 **15–17 天**（原“能玩通”版 10–11 天）。

### 3.6 本专章的风险

| 风险 | 对策 |
|---|---|
| 过拟合薄样本（诱惑 11、碎片 17、放弃 139） | 设最小样本门槛：n < 200 的度量**只做结构一致、不拟合数值**，并在 `calibration.json` 标 `low_confidence` |
| 语料混杂构建（1.120.0 与 1.120.1）与单一账号/区域/时间窗 | **只有 1.120.1 样本进拟合集**，1.120.0 作漂移对照；`calibration.json` 记录构建与样本数 |
| 幸存者偏差 | 地图来自 `StartLimtoChess` 回包的**全图**，无偏；`reachedSection` 有偏（玩家主动放弃）→ 不用于难度拟合 |
| 「通过检验」被误读为「与官方同分布」 | 文档口径统一写「**不可区分**（fail to reject）」，不写「一致」 |
| 某度量怎么都过不了 | 先怀疑**条件缺失**（应先分层：段 / 几何 / 惩罚状态），而不是加自由参数；分层后仍不过则记入 `drift.md` 并标注 |
| 游戏更新后参数变 | 参数全从静态表读 + 更新后重跑 `calibrate`/`verify`；`auto_offset_pipeline` 已覆盖 dump 环节 |

---

## 4. 分阶段实施

每个阶段都有独立的真机验收，不做「一次性写完再看」。

### P0 · 取证与契约固化（0.5 天）

1. 用抓包生成 `docs/limto/wire-contract.json`：15 端点 req/res 字段集、枚举取值、
   每个字段在真机上的取值分布与一条样例；以 **1.120.1** 样本为主。
2. 把 `Server/ReqPacket_*.cs` / `ResPacket_*.cs` / `LimtoChess*.cs` 的 public 字段导出成表，
   与抓包**逐字段对账**；差异（1.120.0 导出 vs 1.120.1 抓包）记入 `docs/limto/drift.md`。
3. 产出 `docs/limto/state-machine.md`：状态图 + pending 分派表 + seq 规则 + 各 `result` 字段的消费者
   （客户端哪个屏幕读它）。
- **验收**：15↔15 双源字段集对齐，无未解释差异；枚举取值百分百被抓包覆盖。

### P1 · 骨架 + 只读链路（1 天）

1. 插件工程/构建脚本；宿主加载成功（看 `logs/plugins/OpenLethe.LimtoSchemaCraft.dll.log` 里的 `endpoints mapped`）。
2. `Static/StaticBundle`：装载 schema-craft 六表，启动自检日志（行数、packDefinition 数、enemySet 数），
   **缺表只降级不崩**（逐表容错）。
3. 端点 1 与 14 的只读实现（无局时 `result` 不含 `run`）。
4. 顺带验证 **入口横幅可点**（0.1 的推理）。
- **验收（真机）**：主界面 → 图式构筑横幅 → 进入主界面，能看到 `playCount/bestSection=0/-1`
  与「抽卡次数 3」；`logs` 里 200 + 无 resync 风暴。

### P2 · 建局与地图（2 天 + 校准 2~3 天，最重的一块；分布校准见 §3.5）

1. `startPersonalitySelect` 下发值取自静态表（真机值：manualBudget 6 / manualMaxCount 4 /
   manualTopCost 6 / manualTopCostMaxCount 1 / autoBudget 10 / autoMaxCount 4）。
2. `RollLimtoChessAutoSelect`：按 `catalog.personalityList` 的 `cost` 加权抽 4 个人格 + 组成 deck；
   `autoSelectChanceLeft` 3→2→1→0。
3. `StartLimtoChess`：
   - `map.steps[0] LAYOUT_SECTION_BANDS`：按 `sectionBands.shapes`(14 种 × 5 段) +
     `concepts`(LOOP/BRANCH/STUBS/SNAKE/MAZE/TREE/CHAIN 带权重) 生成 X/Y 布局与 `links`，
     约束 `minOverlap` / `maxMapWidth 20` / `maxMapHeight 11` / `mapAttempts 12` / `maxFailures 60`；
   - `map.steps[1] ROOM_CONTENTS`：房间类型（START/NORMAL/ELITE/REST/TEMPTATION/EVENT/
     SECTION_BOSS/FINAL_BOSS）、`enemySetId` 从 `catalog.enemySetList[roomType→sections]` 取、
     `packGrade`、`eliteEffects` 从 `eliteEffectList` 按 `minSegment/maxSegment` 取、
     `fallbackRoomTypes` 兜底；
   - `startRoomId` / `sectionBossRoomIds` / `sectionAreas` / `vision`（仅起点揭示）；
   - `state`：30 个字段全部初始化（真机样例已在 §0.5 抄录），`seed`/`clientSeed`/`startDate`/`stats`。
4. **可重放性**：同 seed 必得同图（单测锁定），避免「刷新变图」类怪象。
- **验收（真机）**：抽卡 → 开局 → 进入地图界面，看到 5 段 40+ 房间与连线，起点高亮。

### P3 · 掷骰与移动（1 天）

1. 端点 4：`dice.faces=[1,1,2,2,2,3,3,3]` 均匀抽样 → `lastRoll{value,reachableRoomIds}`，
   按图上距离（`links` 的曼哈顿/跳数）算可达集，`rollCountInSection++`（上限 30）→ `MOVE_SELECT`；
   同步揭示 `revealedRooms` / `vision`。
2. 端点 5：校验 `roomId ∈ reachableRoomIds`；按房间类型分派（战斗 → `IN_BATTLE` + `currentBattle`；
   REST/EVENT → `CHOICE` + `pending`；NORMAL/ELITE 房也先给 `PACK_OFFER` 还是先打——以抓包顺序为准，
   1.120.1 样本里是 `Move → EndBattle → PACK_OFFER`）。
3. `visitedRoomIds` / `section` / `currentRoomId` 推进；区段 Boss 房间推进 `section`。
- **验收（真机）**：能在地图上连续走完第 1 段并打一场。

### P4 · 战斗结算（1.5 天）

1. 端点 6：接收 `isWin/mpList/damageList/formationOrder/retryCount/isGiveUp/danteAbilityLogs/abnormalityLogs`；
   - 更新上阵罪人 `mp`（**夹到 [MentalMin, MentalMax] = [-45, 45]**，负值合法）；
   - `normalWinCount/eliteWinCount/bossWinCount` 递增；
   - 等级推导 `35 + 1×normal + 2×elite + 2×boss`；
   - `rerollChance`、`rerollCountInBattle`、`stats`；
   - 胜 → `CHOCIE` 并生成 `PACK_OFFER`；败 → 可重试（`retryCount`）或 `END_FAIL`；
     `isGiveUp` → `END_GIVE_UP`。
2. **不做真实战斗推演**：胜负/伤害由客户端上报（官方就是客户端上报），服务端只做一致性检查与状态推进。
- **验收（真机）**：打赢/打输/放弃三条分支都能正确推进（不卡在 `IN_BATTLE`）。

### P5 · 构筑（卡包 / 休息 / 事件 / 奖励）（2.5 天 + 校准 1.5~2 天；见 §3.5）

1. 端点 7 按 `pending.kind` 分派：
   - `PACK_OFFER`：`roomPacks` 从 `packDefinitionList`(50) 按 `labelKind`(KEYWORD/ASSOCIATION/SINNER)
     + `packGrade` + `tierFallbackOffsets` 生成；`offerIndexes`/`shownIndexes`/`selectCount`；
     请求的 `selectedIndexes` 是 **`offerIndexes` 的下标（展示位）**，不是 `roomPacks` 下标；
   - `PACK`：`cards`(PERSONALITY/EGO) + `selectCount`(含 EGO) + `egoSelectCount` +
     `cardSlots`/`slotRerollCounts`，应用选择 → 更新 `sinners[].personalityId/sync/egos/shard`；
   - `REST`：`restOptionList`(3) → REROLL_CHANCE / SYNC_UP / FREE_ROLL；
   - `EVENT`：`eventList`(11) → `eventOptions`/`eventPick`，应用 `hardshipTable` 代价；
   - `ELITE_REWARD`：`eliteRewardOptionList`(4) → CHANGE_PERSONALITY/NEW_PERSONALITY/SHARD/SKIP。
2. 端点 8（区段 Boss 奖励）：`sectionBossRewardList`(4，按 section) 的 `optionList`
   → `rewardOptions`（10 种 `RewardOptionType`）+ `giftIds` + `reserveRoll`；
   请求带 `giftIndex/optionIndex/targetGiftIds/targetSinnerIds/cardIndex/rosterDropSinnerIds/packSinnerId`。
3. 端点 9（诱惑）：`temptationList`(DEFAULT，按段 `maxPerSection`、`slotList` 的滚费权重)。
4. 端点 10（通用碎片）：`universalShard.gainPerShard`。
5. 端点 11/12（重抽）：耗 `rerollChance`。
- **验收（真机）**：一整段里的卡包选择/重抽/休息/事件/精英奖励/区段 Boss 奖励全部可交互并生效。

### P6 · 终局与领奖（1 天）

1. 端点 13（放弃）、14（战报）、15（领奖）：
   `rewardList` 按 `reachedSection` + `sectionClearRewardList` 结算 → 写 `Account.ItemList`；
   `record{playCount, clearCount, bestSection}` 落盘；`passExp{battleExp,bonusExp,acquiredExp,weeklyExp,weeklyLimit}`；
   `autoSelectBonusCount` 返还抽卡次数。
2. 清局：`run = null`，`GetLimtoChessInfo` 回到无局形态。
- **验收（真机）**：领奖后道具真的进了背包；重进 `playCount+1`、`bestSection` 正确。

### P7 · 硬化 / 回归 / 打包（1 天）

1. 单测（xunit，随插件工程）：地图同 seed 可重放、`seq` 不变量（含乱序拒）、`pending.kind` 分派、
   MP 夹取、等级公式、卡包 `selectCount` 与 EGO 槽、`offerIndexes` 索引空间。
2. **回放式验收**：用 1.120.1 真实 req 序列喂插件（随机部分打桩），断言状态推进与回包字段集
   与真机同构（不做字节级 diff）。
3. 崩溃/重启恢复：进程重启后有进行中局，`GetInfo` 能复原。
4. 打包：把 `artifacts/plugin/` 整目录拷进服务端发布包的 `plugins\limto-schemacraft\`
   （包自带 `plugins\`，且框架升级保留它；`packaging/build-server.ps1` 之后也可加一步自动拷贝）。
5. 文档：`docs/02-使用说明.md` 增补「图式构筑」开关与已知限制。

**总估**：「能玩通」约 10–11 个工作日；若要做到「分布不可区分」再加约 5–6.5 天校准（见 §3.4/§3.5），合计 15–17 天。P2/P5 是两个大头。

---

## 5. 风险与对策

| 级别 | 风险 | 对策 |
|---|---|---|
| P0 | **服务端内部算法不可见**：真实地图种子、包权重、敌人强度都在官方后端 | 明确目标降级为「客户端能玩、能推进、能领奖」；用静态表参数 + 自身随机；文档写清「非官方还原」 |
| P0 | 客户端对字段有硬性假设（`vision` 覆盖范围、`sectionAreas`、`bossStageUnlocked`、`currentBattle` 结构）——猜错就崩 UI | P0 阶段把每个 `result` 字段的**客户端消费者**查清（`LimtoServerStateAdapter.cs` 401KB 是权威）；未明的字段照抓包原样形态下发，宁可「多给」不「少给」 |
| P1 | 入口横幅仍是灰的（0.1 推理成立但未真机验证） | P1 第一个验收点；失败则排查 `unlockcode` 表在运行期 flat layout 的分组（`StaticDataTables` 已含 `unlockcode`） |
| P1 | 1.120.1 与反编译 1.120.0 的字段漂移 | 抓包为准；`auto_offset_pipeline` 已有「游戏更新 → 解密 → dump」流水线，可重跑取证 |
| P1 | 事件系统语义未知（11 个 `eventList`，`effect` 字符串如 `SwapCostUpPick`/`hardshipTier`） | 先支持最小子集；未知 effect 回退 `SKIP` 并记日志，不阻塞主循环 |
| P1 | 客户端 UI 可能校验「背包里真有的 EGO/人格才能选」 | 下发的 `egoIds`/`personalityId` 必须取自 `catalog.egoIds`/`personalityList` 白名单 |
| P2 | 整局可达 179 请求，插件若有状态泄漏/竞态会出现难查的错位 | 每请求独立解析 + 文件状态 + 进程内单锁；`seq` 严格校验，不符即返业务错误让客户端 resync |
| P2 | 插件无法覆盖 `/api/LoadUserDataAll`（路由先注册者赢） | 该端点不需要改（0.1）；若将来要「按需解锁」，需要主体加一行——届时单独立项 |

---

## 6. 需要你拍板的 4 件事

1. **保真度目标**：我建议 **A = 能玩通**（客户端全程无卡死、奖励能领、记录正确），
   不追求与官方数值一致的随机结果。若你要 B（尽量贴近官方数值/难度曲线），P2/P5 会翻倍。
2. **奖励是否真的进背包**：需要写 `Account.ItemList`（EF）。我建议**要**，否则「玩完没收获」体验残缺。
3. **是否允许动 OpenLethe 主体**：本计划默认**零主体改动**（纯插件）。若 P1 发现入口解锁不成立，
   才需要主体一行改动，届时先问你。
4. **是否只做「单人单局」**：默认沿用私服既有约束（单用户、单局、无并发）。

---

## 7. 参考与取证索引

- 需求/协议分析（SeedOfMirror）：`docs/ANALYSIS-LIMTO-SCHEMACRAFT-LOGIC-ENDPOINTS.md`、
  `docs/ANALYSIS-LIMTO-SCHEMACRAFT-DEFECTS-2026-11-26.md`（缺陷表里每一条「服务端该做什么」都可反推为本项目的要求）
- 反编译：`il2csharp/out/limbus-live/live20261126/Assembly-CSharp/{Server,Limtochess}/`
- 抓包：`SeedOfMirror-server/.local/captures/**/events.jsonl`（本机 2667 份，412 份含 Limto；
  当前构建 1.120.1）
- 静态表：`PortableLethe/server/src/OpenLethe.Resources/StaticData/static-data/schema-craft*/`
- 宿主契约：`server/README.md`（DLL 插件一节）、`server/src/OpenLethe.PluginHost/`
