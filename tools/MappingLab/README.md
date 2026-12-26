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
