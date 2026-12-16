服务端 v0.1.14（framework-dependent，需 .NET 9 / ASP.NET Core 9 运行时）

## 新能力：`AssetFetchMode=private`

给「只走私服镜像、绝不回源官方 CDN」的发行形态用（PortableLethe 社区版）。仍是同一个包、同一条自动更新链，
没有条件编译分叉 —— 模式是运行时的：

| 取值 | 上游 | 缺件 |
|---|---|---|
| `cdn`（默认） | 官方 CDN / `AssetCdnBase` 镜像；非主桶仍是 `https://{host}` | 回源 |
| `local` | 无 | 404 |
| `private` | 只认 `AssetCdnBase` + `AssetCdnMap[origin]` | 404，**不回退官方** |
| 其它 | —— | 拒绝启动（拼错不许静默变 `cdn`） |

- 启动自检：`private` 但没有上游、或上游/映射值指向 `*.limbuscompanycdn.org`、`*.cloudfront.net` → 抛异常终止，
  日志写明原因。旧版本没有这条保护：不认识的取值会被当成 `cdn`，两个补丁清单桶（`downloadfmod` / `downloadcommon`）
  会直接打到官方域名。
- `AssetCdnMap`：`host=base;host=base`，用于给某个桶单独指定镜像（社区镜像目前只搬了 Addressables 那棵树）。
- `AssetPrefetch` 在 `private` 下跳过任何不在允许上游里的目标 —— 否则上一轮 `cdn` 模式记录的官方 origin 会被
  预热服务回放，这是第二个、也更隐蔽的出口。

## 新路由

`GET /portablelethe/info` →

```json
{ "assetMode": "private", "assetUpstream": "https://assets.lethelc.site",
  "assetMap": {}, "assetCatalogSource": "cdn", "officialFallback": false, "version": "0.1.14" }
```

客户端（社区版）在起服后读它做闸门：老包 404 / 模式不对 / 上游是官方 → 拒绝进游戏。

## 兼容性

- `cdn` 分支逐字未改（框架包行为不变），单元测试 `CdnMode_KeepsTheOfficialBucketHost` 钉住。
- 新增 8 项测试（`AssetUpstreamPrivateModeTests`）：非映射桶去镜像、映射生效、`cdn` 行为不变、
  三种错误配置拒启、`/portablelethe/info` 内容、预取跳过。
- 测试结果：`dotnet test --filter "FullyQualifiedName~AssetUpstream|FullyQualifiedName~AssetProxy"` → 25/25 通过。

## 与框架包配套

必须与 PortableLethe 框架包 **v0.1.13** 配套（框架的 `cdn` 行为未变；社区版两个 DLL 依赖本版本提供的
`/portablelethe/info` 与 `private` 模式）。
