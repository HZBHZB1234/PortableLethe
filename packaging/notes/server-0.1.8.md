PortableLethe 服务端 0.1.8（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

- **存档面板：本地化文本与物品名称**（`/dashboard`）
  - 两个**互相独立**的设置：**页面语言**（中文 / English，界面文案）与**文本语言**（名字来源）
  - 文本语言来源：游戏自带的 `en` / `jp` / `kr`（`LimbusCompany_Data\Assets\Resources_moved\Localize\<lang>`），
    以及 `LimbusCompany_Data\lang\` 下每个已装汉化包；默认值取 `lang\config.json` 的 `lang`
  - 人格、E.G.O、罪人、物品名字都跟随文本语言：`Yi Sang / イサン / 이상 / 李箱`，
    `Crow's Eye View / 烏瞰刀 / 오감도 / 乌瞰刀`
  - 罪人名字改为从同一张人格表推导，不再用服务端硬编码的英文数组
  - 新端点：`POST /dashboard/languages`（列出可用来源与默认值）、`POST /dashboard/items/catalog`
    （合并 `Items*.json` 的 id→名称表）；名字接口都接受 `lang`，未知语言回退英文
- **物品编辑不再要求填裸 ID**：每行是「名称下拉」（`免费狂气 · #2`，原生 select 可直接键入名称搜索），
  ID 作为小字印刷；只有游戏文本里没有名称的条目才需切到「自定义 ID…」，此时会标注「无名称 · #20051」。
  仍然只保存 `{item_id, num}`；留 0 的行忽略
- 修：面板立绘的 8 秒兜底计时器在 `loading=lazy` 图片**尚未开始下载**时就判死，导致首屏以下的卡
  （人格 197 张 / E.G.O 122 张）全部退化成文字且不可恢复。现在计时器等 `loadstart` 才起，
  兜底顺序 主 URL → 备用扩展名 → 文字牌，文字牌可点击重试
- 静态数据引导改为镜像 en/jp/kr 三语（原先只镜像 en），语言包在游戏目录搬走时仍可用
- 无鉴权、单用户、SQLite；静态数据不进包
- 必须与框架包 v0.1.10 及以后配套

