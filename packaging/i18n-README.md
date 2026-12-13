# 启动器语言覆盖文件（i18n override）

启动页、设置、模组策略、卸载确认框和「启动器更新」窗口的文案，都可以在不重新编译
`winhttp.dll` 的前提下替换：在本目录放一个 `<语言标签>.json`，然后在 设置 → 语言 里
选中它（或把 `PortableLethe/launcher.json` 的 `"Language"` 设成该标签）。

内置语言：`zh-Hans`（简体中文）、`en-US`（English）。内置语言也可以被同名的覆盖文件
部分覆盖，例如只想改几条中文措辞。

## 文件格式

UTF-8 编码的 JSON，一个对象：

```json
{
  "_name": "日本語",
  "_font": "Yu Gothic UI",
  "PAGE_TITLE": "起動方法を選んでください",
  "PAGE_BTN_VANILLA": "通常起動",
  "PAGE_BTN_PRIVATE": "プライベートサーバー"
}
```

- `_name`：在「设置 → 语言」列表里显示的名字（缺省用文件名）。
- `_font`：界面字体名（缺省 `Microsoft YaHei UI`；换成带目标语言字形的字体）。
- 其余键：字符串 ID。**缺哪条就回退英文，再回退中文**，所以可以只翻译一部分。

## 语言标签与自动选择

`Language` 为 `auto`（默认）时跟随系统 UI 语言：

| 系统语言 | 选中 |
|---|---|
| 中文（任意地区） | `zh-Hans` |
| 日语 / 韩语 | `ja-JP` / `ko-KR`（需要本目录里存在对应文件，否则回退 `en-US`） |
| 其它 | `en-US` |

把 `ja-JP.json` 放进本目录后，日语系统会自动用上它，无需改任何设置。

## 完整键清单

按界面分组（与 `winhttp.dll` 内的表一一对应）：

启动页：`PAGE_TITLE`、`PAGE_SUBTITLE`、`PAGE_BTN_VANILLA`、`PAGE_BTN_PRIVATE`、`PAGE_BTN_SETTINGS`、
`PAGE_BTN_OFFICIAL`、`PAGE_DESC_VANILLA`、`PAGE_DESC_PRIVATE`、`PAGE_DESC_OFFICIAL`、
`PAGE_HINT_OFFICIAL`（`PAGE_HINT_OFFICIAL` 只在
`PortableLethe\official` 里有模组、启动页出现第三张卡片时才显示）

设置页导航：`SET_NAV_GENERAL`、`SET_NAV_NETWORK`、`SET_NAV_MODS`、`SET_NAV_ABOUT`、
`SET_MAINTENANCE`

设置项标签：`SET_TITLE`、`SET_SERVER_PORT`、`SET_ACCEL`、`SET_MODS`、`SET_MANIFEST`、`SET_ASSET`、
`SET_NET`、`SET_CATALOG`、`SET_MODPOLICY`、`SET_SERVER_AUTO`、`SET_FW_AUTO`、`SET_FW_VERSION`、
`SET_LANGUAGE`、`SET_TOPMOST`、`SET_CHECK_NOW`

设置项提示与按钮：`SET_HINT_SAVE`、`SET_HINT_SERVER`、`SET_HINT_FW`、`BTN_SAVE`、`BTN_CANCEL`、
`BTN_MODPOLICY`、`BTN_UNINSTALL`

取值标签：`ACCEL_AUTO`、`ACCEL_PROXY`、`ACCEL_DIRECT`、`ASSET_LOCAL`、`ASSET_CDN`、`CATALOG_LOCAL`、
`CATALOG_CDN`、`CATALOG_BUNDLED`、`NET_ALLOW`、`NET_BLOCK`、`TOGGLE_ON`、`TOGGLE_OFF`

模组策略：`MP_TITLE`、`MP_HINT`、`MP_NOTE`、`POLICY_AUTO`、`POLICY_HOLD`、`POLICY_UNTRACKED`

卸载：`UNINSTALL_TITLE`、`UNINSTALL_CONFIRM`、`UNINSTALL_DONE`、`UNINSTALL_DONE_LATE`

启动器更新窗口：`UPD_TITLE`、`UPD_CHECKING`、`UPD_LATEST`、`UPD_AVAILABLE`、`UPD_DOWNLOADING`、
`UPD_BYTES`、`UPD_EXTRACTING`、`UPD_VERIFYING`、`UPD_STAGED`、`UPD_SIZE`、`UPD_CURRENT`、
`UPD_ERR_NET`、`UPD_ERR_HTTP`、`UPD_ERR_MANIFEST`、`UPD_ERR_SHA`、`UPD_ERR_ZIP`、`UPD_ERR_DISK`、
`UPD_ERR_APPLY`、`UPD_ERR_UNKNOWN`、`UPD_BTN_UPDATE`、`UPD_BTN_LATER`、`UPD_BTN_IGNORE`、
`UPD_BTN_RESTART`、`UPD_BTN_RETRY`、`UPD_BTN_CLOSE`、`UPD_BTN_NOTES`、`UPD_BTN_MANUAL`、
`UPD_BTN_CANCEL`

存档面板（设置页按钮 + 它打开的窗口）：`SET_BTN_DASHBOARD`、`DASH_TITLE`、`DASH_STAGE_RUNTIME`、
`DASH_STAGE_SERVER`、`DASH_READY`、`DASH_STOPPED`、`DASH_BTN_OPEN`、`DASH_BTN_STOP`、`DASH_HINT`、
`DASH_ERR_NO_RUNTIME`、`DASH_ERR_NO_SERVER`、`DASH_ERR_NO_HEALTH`、`DASH_ERR_GAME_RUNNING`、
`DASH_ERR_DUPLICATE`、`DASH_ERR_SKIP_SERVER`、`DASH_ERR_SERVER_EXITED`、`DASH_ERR_NO_HOST`、
`DASH_ERR_LAUNCH`、`DASH_ERR_HOST_EXITED`、`DASH_ERR_EXCEPTION`、`DASH_ERR_UNKNOWN`

语言名：`LANG_AUTO_FORMAT`（含一个 `%s`：当前语言名）、`LANG_NAME_ZH_HANS`、`LANG_NAME_EN_US`

## 格式化字符串

带 `%s` / `%d` 的条目必须保留占位符与顺序：

| 键 | 占位符 |
|---|---|
| `UPD_LATEST` | `%s` 版本号 |
| `UPD_AVAILABLE` | `%s` 新版本、`%s` 当前版本 |
| `UPD_DOWNLOADING` | `%d` 百分比 |
| `UPD_BYTES` | `%d.%d` 已下载 MB、`%d.%d` 总量 MB |
| `UPD_EXTRACTING` / `UPD_VERIFYING` | `%d` 当前、`%d` 总数 |
| `UPD_STAGED` / `UPD_CURRENT` | `%s` 版本号 |
| `UPD_SIZE` | `%d.%d` MB |
| `UPD_ERR_HTTP` | `%d` HTTP 状态码 |
| `UPD_ERR_ZIP` | `%s` 失败原因 |
| `UPD_ERR_APPLY` | `%s` 失败原因 |
| `LANG_AUTO_FORMAT` | `%s` 当前语言名 |

换行用 `\r\n`（`MP_HINT`、`UNINSTALL_CONFIRM` 等是整段文本）。
