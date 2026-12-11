PortableLethe 服务端 0.1.13（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

必须与框架包 **v0.1.12** 及以后配套（本包无接口变化，纯服务端）。

## 本版修复

### 1. 面板「直接设为已通关」后章节仍不全通

症状：存档面板点了「重置章节状态」并勾选「直接设为已通关」，重启游戏后主线章节依然显示未通关。

原因：默认章节树来自 `static-data/stagenodereward/`，而扁平静态数据的表名匹配只认
`<表名>-<键>`。ProjectMoon 的老表把键直接粘在表名后面（`stagenodereward1-0`、
`stagenodereward91-30`），于是 50 个剧情表文件里有 32 个（616 个节点里 398 个）**不属于任何表**：
服务端只看到 part 1 的 subchapter 105..110 和 part 91 的 9128，写进存档的就是这份残缺树。
客户端对树里没有的章节/节点一律返回 NOTEXIST（未通关），而通关记录也只能写进树里已存在的
节点——缺失的那几章连「真去打一遍」都记不下来。

修复：表名匹配增加 `<表名><数字>…-…` 规则（最长表名优先，`ego-gift-*` 不会被 `ego` 抢走）。
实测归位 57 个文件：`stagenodereward` 18→50、`mirrordungeon` 29→45，另有
`abnormality-unit`、`abnormality-part`、`enemy-skill`、`skill-abnormality`、
`ego-gift-mirrordungeon` 各 1–2 个（原先被更短的表名前缀吃掉）。
修复后「直接设为已通关」写入 **616** 个节点（part 1：11 sub / 321 节点；part 91：28 sub / 295 节点）。

> 已经用旧版点过「直接设为已通关」的存档：升级后**再点一次**即可补全；也可以直接改库
> （`Accounts.ChapterState`）。

### 2. 游戏内「兑换码」按钮点不动

原因：`/api/GetUserCouponState` 一直是「通用默认应答」桩，恒回 `ispossiblestate=false` 且没有
解除时间。客户端兑换码弹窗先问这个接口再显示自己，拿到 false 后让 `_updateStateDate` 保持
null，随后在 `UpdatePopup()` 里对它取 `ToString()` 抛异常——弹窗打不开，之后每次点击都在
同一处再抛。表现为按钮「点不动」。

修复：改为真实处理器。本机私服不做兑换码限流，恒答「可以输入」；「存档面板改完 → 回游戏输
一次兑换码刷新」的流程因此恢复可用。

## 自 0.1.9 起累积的其它改动（此前只有本机版本，未发过包）

- **存档面板立绘改为从游戏自己的 bundle 解包**：自写 PNG 编码器（单张 E.G.O 650 ms → 75 ms）、
  缓存加 stamp 失效（游戏更新不再整片陈旧）、启动后台预热 319 张（预热后取图 6–25 ms）
- 面板：搜索两个网格、E.G.O 按罪人分组、卡面显示 id、按启动器语言取文案、`/` 重定向到
  `/dashboard`、`launcher.json` 从启动器所在目录读
- 启动阶段提示（面板窗口能看到服务端正在做哪一步慢操作）
- 资源层：catalog / 补丁清单 10 分钟 TTL 缓存与启动预取、缺件负缓存、故障上报去重
  （上游 404、local 缺件、bundled 告警各一行汇总，不再刷 33 行相同日志）

## 验证

- `dotnet build` 0 警告 0 错误；全量 989 项测试 974 通过，15 项失败均为既有 MD 用例
  （与 0.1.10 记录一致）
- 临时实例：`/api/GetUserCouponState` → `ispossiblestate=true`；
  `/dashboard/chapterstate/complete` → 616 节点（见上）
