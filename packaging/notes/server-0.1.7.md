PortableLethe 服务端 0.1.7（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）。

- **新增存档面板：`http://127.0.0.1:<端口>/dashboard`**（默认 5180），纯前端零依赖（`wwwroot\dashboard`，
  index.html + app.css + app.js，约 50 KB，随包发布）
  - 人格：罪人筛选 / 批量设等级 / 只看自定义 / 逐条等级与同步，整表保存
  - E.G.O：卡片显示 **名称 + 罪人 + id**（官方页面只有裸 id），逐条同步阶段
  - 存档：游戏内 ID、等级 / 体力 / 经验、重置地牢存档、重置章节状态（可勾选「直接设为通关」）、
    镜牢 / 剧情地牢 / 剧情镜牢 / 铁道的 JSON 状态编辑器
  - 物品与账号：名称 / 等级 / 体力 / 经验 + 物品行编辑，以及一键满级、全解锁
  - 中英切换、立绘开关（离线自动降级为文字）；改动在下次 `LoadUserDataAll`（重登/切场景）生效
- 新增 `POST /dashboard/egos/localize`（本仓库独有）：从 `EN_Egos.json` 取 E.G.O 名称
- `/dashboard/userinfo` 在存档列为空时返回与 `/admin` 相同的默认值（不再是一个页面 200 / 另一个 0）
- `/admin` 保留为无 JavaScript 兜底页，并加了指向 `/dashboard` 的链接
- 修：静态文件与回环守卫必须在 `UseRouting` **之前**、身份中间件必须在**之后**，否则资源被 SPA
  fallback 吃掉、或每请求都退回本地账号（顺序已在 `Program.cs` 注释里写死）
- 无鉴权、单用户、SQLite；静态数据不进包，从本机 Unity 缓存解析
- 必须与框架包 v0.1.10 及以后配套（框架侧平铺安装，升级保留 `plugins\` / `data\` / `logs\`；`wwwroot` 由服务端包提供）
