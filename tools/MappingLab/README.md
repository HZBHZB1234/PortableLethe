# MappingLab P1 离线实验

此工具只在独立目录生成和验收候选。没有启动游戏、修改配置、部署、下载、官方接管或清理缓存的命令。开发机构建需 net6.0 SDK 兼容环境和与被测框架一致的 BepInEx/core、dotnet 目录。已测运行路径使用框架自带的 PortableLethe/runtime 9.0.11。运行实验进程时无需 SDK、Python、IDA 或 Il2CppDumper。

## 复现这次的冷启动实验

在 PowerShell 7 中运行。旧 DummyDll 和 SDK 只用于开发端制作基线和构建实验工具。将 seed.gz 视为初始包内置数据。不要把现有 interop、已恢复 metadata、当前官方表、插件或程序配置复制到实验根目录。两个 cold 过程都会重建 metadata 和代理，需数分钟和数 GB 可用内存。测试的 Unity 版本明确传入。

~~~powershell
$ErrorActionPreference = 'Stop'
$game = 'C:\Program Files (x86)\Steam\steamapps\common\Limbus Company'
$lab = 'E:\desktop\work\LimbusDecompile\logs\mapping-lab-1225'
$proj = 'E:\desktop\work\PortableLethe\tools\MappingLab'
$work = 'D:\MappingLab-' + [guid]::NewGuid().ToString('N')
New-Item -ItemType Directory $work | Out-Null
dotnet build $proj -c Release "-p:BepCore=$game\BepInEx\core" -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'build failed' }
Copy-Item "$proj\bin\Release\net6.0" "$work\app" -Recurse
Copy-Item "$game\PortableLethe\runtime" "$work\runtime" -Recurse
Copy-Item "$game\BepInEx\unity-libs" "$work\unity-libs" -Recurse
Copy-Item "$game\GameAssembly.dll","$game\LimbusCompany_Data\il2cpp_data\Metadata\global-metadata.dat" $work
function Invoke-MappingLab {
    & "$work\runtime\dotnet.exe" --roll-forward Major "$work\app\MappingLab.dll" @args
    if ($LASTEXITCODE) { throw "MappingLab exit $LASTEXITCODE" }
}
Invoke-MappingLab selftest
Invoke-MappingLab seed "$lab\old\Assembly-CSharp.dll" "$work\seed.gz"
Push-Location $work
try {
    Invoke-MappingLab cold GameAssembly.dll global-metadata.dat unity-libs 6000.3.12f1 probe
    Invoke-MappingLab match-dummy seed.gz probe\Assembly-CSharp.dll pairs.json rejected.json
    Invoke-MappingLab draft pairs.json probe\Assembly-CSharp.dll probe\proxies\Assembly-CSharp.dll GameAssembly.dll draft
    Invoke-MappingLab cold GameAssembly.dll global-metadata.dat unity-libs 6000.3.12f1 mapped draft\candidate.csv.gz

    # 仅验收阶段可以读取官方对照和插件
    $ref = "$lab\verified\Assembly-CSharp.dll"
    $csv = "$lab\reference\RenameMap.csv"
    Invoke-MappingLab audit pairs.json $ref $csv audit.json rejected.json
    Invoke-MappingLab reference probe\proxies\Assembly-CSharp.dll $ref $csv reference.json
    $plugins = (Get-ChildItem "$game\BepInEx\plugins" -Filter *.dll -Recurse).FullName
    Invoke-MappingLab verify draft mapped\proxies\Assembly-CSharp.dll $ref $csv verify.json @plugins
} finally { Pop-Location }
~~~

旧路径可用 `match seed.gz rawInterop.dll pairs.json [rejected.json]` 回归。单独检查插件可执行 `plugins proxy.dll plugin.dll ...`。输出文件和阶段目录须全新，运行失败后保留目录，换新路径重跑。

## 判定边界

- `audit` 按 Target 和 Raw 双向核对。只有两端都不在官方表里才算 outside。重复、单向占用和两端错配都拒绝。缺失报告附带候选生成的拒绝原因，需显式传入同轮 rejected.json。参考表使用精确分号双列，嵌套类型统一为点，叶名沿用键前缀。
- `draft` 只选取与本次插件相关的一小组类型。另用枚举常量、接口签名和两个实现的泛型字段识别四个类型。旧版本构造函数的 url、requestJson 参数语义，以及插件访问的目标名属于内置实验约定。只识别特定 Windows x64 代码形态。通过当前构造函数保存和写入的参数、注入字段偏移、简单 getter 读偏移和代理初始化 IL 交叉定位。未实现任意控制流分析。UUID 用排除法，AddData 用唯一有调用者的签名，跨版本仍需复核。任何关键匹配不唯一会中止。
- `candidate.csv.gz.json` 约束 GA、生成器、正则和压缩文件哈希。它用于阻止实验误用，与生产缓存设计分离。请保证同轮输入一致。没有绑定全部依赖、Unity 库和 metadata，也没有签名或自动回滚。
- `reference` 在无 map 占位程序集和官方对照之间核对成员。键随类型重命名而变化时，单列只核对原生身份与签名的结果。`verify` 检查自建 map 行、证据、生成后的类型身份、具体字段字符串或方法 token、代理签名及插件直接引用。identity-only 不证明官方认可这个名称。方法 token 只能在同一构建内比较。
- 插件报告只统计直接指向 Assembly-CSharp 的 TypeRef 和 MemberRef，按声明类型、名称、程序集简单名、签名和公开成员检查，统一基础类型门面和泛型位置。未模拟 CLR 完整解析、反射、Harmony 补丁、运行时路径或业务语义。0/0 表示没有这类引用。
- 退出码 1 表示输入、生成、格式或文件错误，2 表示冲突或绑定失败，3 表示缺关键覆盖或插件依赖。0 仅代表对应命令检查通过。audit 允许未覆盖项，verify 允许有身份和签名证据的表外成员。selftest 使用内存夹具，无需真实样本。

## 整份接管的离线回放

独立库 `core/PortableLethe.Mapping` 只负责读取本机 v39 资源的 LETHENAMES v1 段和保存选择结果。未挂接 Shim。没有后台任务、网络请求、游戏目录写入或配置切换。以下命令接在前一节之后，使用已经通过 verify 的 draft 和 mapped。official 只为离线重建提取官方原始 gzip，写入的 .json 表示本地实验生成条件。提取成功不代表接管。

~~~powershell
$resource = 'E:\desktop\work\LimbusDecompile\logs\lethe-official-20261225\LimbusCompany_Data\il2cpp_data\Resources\System.JsonExtensions.dll-resources.dat'
Push-Location $work
try {
    Invoke-MappingLab cache-test fixtures
    Invoke-MappingLab official $resource GameAssembly.dll official
    Invoke-MappingLab cold GameAssembly.dll global-metadata.dat unity-libs 6000.3.12f1 official-run official\official.csv.gz
    Invoke-MappingLab reference probe\proxies\Assembly-CSharp.dll official-run\proxies\Assembly-CSharp.dll $csv official-check.json
    Invoke-MappingLab replay cache GameAssembly.dll draft mapped $resource official-run "$game\BepInEx\plugins\Lethe.dll"
    # 检查另一组插件。若官方缺依赖，预期退出 3，保留临时结果。
    & "$work\runtime\dotnet.exe" --roll-forward Major "$work\app\MappingLab.dll" replay cache GameAssembly.dll draft mapped $resource official-run @plugins
} finally { Pop-Location }
~~~

回放严格按所传插件集合检查，未知的动态调用不在判定范围内。传入某个 DLL 即将其直接引用全部视为必需。运行时是否启用该插件需由将来的启动集成决定。冷启动和回放输入均应来自可信本地归档，不接受任意第三方资源。回放依赖 run.json 和本地证据，不验证发布者签名，也未绑定每个代理 DLL 的字节。

- 首先验证临时代理，再单独验证整份官方结果。两次使用相同 GA、Unity、metadata、生成器、正则和方法引用扫描设置。检查样本的关键类型原生身份、三个字段代理和插件直接依赖。发布方程序集标识只作诊断。回放失败不会混入任何官方条目。
- 缓存按 GA、环境、插件集合、模式、正则和扫描设置分区。环境标识由调用方提供，回放示例使用 metadata、Unity 和生成器。生产集成仍需包括其余依赖、Unity 库和验证逻辑版本。原版模式跳过缓存操作。读取缓存不触发网络检查。
- 对有效字典按键排序后比较，忽略来源、行序、换行符和 gzip 时间戳。同内容官方确认不会请求重建。新内容经回调通过后以同目录临时文件替换状态，保留上一个有效结果。Rollback 退回同分区前一份并阻止立即重复采用刚退回的内容。验证回调异常会向上传播，旧状态保持不变。状态整体损坏时视为未命中。
- 这是本地选择和回滚层，尚无下载信任校验、官方历史结构基线更新、实际部署或启动时缓存失效管理。不要把实验侧文件复制进游戏目录。

### 12-24 构建回放结果

2026-12-26 在框架自带的 .NET 9.0.11 上执行。17 项原有夹具和 31 项缓存夹具通过。官方原始 gzip SHA-256 为 DE10A355DC10394E197BC3F487DAB8643C73E34DAE771B4089E074CAE1539D11。官方头部的生成器和 Cpp2IL 标识与本地不同，使用本地生成器重建后 279 个成员的原生身份与签名均可核对。其中 24 个占位键随重命名变化。

| 插件检查范围 | 临时结果 | 官方重建结果 | 缓存决策 |
|---|---:|---:|---|
| Lethe.dll | 880/880 | 880/880 | 整份切换，重新打开缓存仍是官方，重复输入无需重建 |
| 12 个 DLL 的直接引用合计 | 2464/2464 | 2459/2464 | 保留临时结果，返回 3 |

第二种情况缺少 LimbusPacketDump 引用的 Server.HttpApiSchema.get_URL、get_ResponseEvent、get_PacketId、get_UUID 和 get_RequestJson。此处模拟所有插件都必需，不代表实际启用状态，也未进行游戏实机验证。

## 单轮生成对照实验

先在独立的 $work 目录中放好游戏副本、已验证的解密 metadata、unity-libs 和便携 runtime。新建目录 app-worker 放入 Release 构建的 PortableLethe.Mapping.Worker 全部运行文件与 seed.gz。以下命令只写全新的实验输出目录。所有生成子进程都由同一份运行时启动，互相串行。

~~~powershell
Push-Location $work
try {
    $env:PL_MAPPING_TIMING = '1'
    function Invoke-ProxySample([string]$verb, [string]$folder, [string]$map) {
        $cmd = @('--roll-forward','Major','app-worker\PortableLethe.Mapping.Worker.dll',$verb,
            'GameAssembly.dll','decrypted-metadata.dat','unity-libs','6000.3.12f1',$folder)
        if ($map) { $cmd += $map }
        & .\runtime\dotnet.exe @cmd
        if ($LASTEXITCODE) { throw "generation failed $folder" }
    }
    Invoke-ProxySample generate probe
    Invoke-ProxySample generate baseline 'probe\draft\candidate.csv.gz'
    Invoke-ProxySample generate-single single
    foreach ($name in 'types.json','evidence.json','candidate.csv.gz') {
        if ((Get-FileHash "probe\draft\$name").Hash -ne (Get-FileHash "single\draft\$name").Hash) { throw $name }
    }
    Invoke-MappingLab compare baseline\proxies single\proxies
} finally { Pop-Location }
~~~

compare 检查文件集合、各程序集类型、字段、属性、方法及扫描属性，方法地址数据库要求逐字节一致。对于本机 x64 版交叉引用缓存，先匹配头部、每个方法的区间和区间外数据，再逐区间核对全部记录及重复次数。只忽略 24 字节记录末尾四个对齐填充字节和区间内部的顺序。另用 verify 检查目标成员实际读取的 IL2CPP 字段和方法，以及插件引用。compare 不比较每个方法的全部 IL，也不证明运行时行为完全一致。

generate-single 供直接测量使用，遇到不支持的版本会退出。实际启动通过 prepare 选择路径并处理回退。对照过期官方资源时可在隔离目录的 PortableLethe/mapping 下放入测试资源，与有效资源的官方首装场景分开运行。
