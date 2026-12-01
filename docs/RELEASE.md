# 构建、发布与回滚

本指南把“能构建”和“可发布”分开。Unity 构建成功只代表产物生成，不代表性能、存档、平台合规、联网和服务端已经验收。

## 1. 发布前检查

在目标分支和干净工作区执行：

```powershell
./scripts/unity-test.ps1 -TestPlatform EditMode
./scripts/unity-test.ps1 -TestPlatform PlayMode
```

编辑器内执行：

1. `Common Frame > Validate Project`
2. 确认 `Bootstrap.unity` 是启动场景；
3. 确认 `ModuleCatalog.asset` 只包含本产品需要的模块；
4. 打开 `Common Frame > Resources` 确认所选后端，并检查对应 Groups 或 YooAsset 收集器中的缺失地址、重复地址和资源依赖；
5. 检查 Build Config 的版本、Build Number、应用标识和输出目录；
6. 在目标设备完成性能、存档、UI、输入、音频、离线和网络验收。

禁止提交：

- `Library`、`Temp`、`Logs`、`Builds`、`ServerData`、`artifacts`；
- `.env`、签名密码、访问令牌；
- `.keystore`、`.jks`、`.p12`、`.mobileprovision`、私钥；
- 含真实用户数据的存档和性能报告。

## 2. Build Config

路径：

```text
Assets/_Project/Config/CommonBuildConfig.asset
```

| 字段 | 说明 |
|---|---|
| `ProductName` | 产品和可执行文件名来源 |
| `Version` | 数字语义版本，如 `1.2.0` |
| `BuildNumber` | 同一版本内递增，Android 映射为 versionCode |
| `ApplicationIdentifier` | Android / iOS 应用标识 |
| `OutputRoot` | 相对 Unity 工程的产物根目录 |
| `BuildResourceContent` | 是否在玩家构建前准备、校验并生成所选后端的资源内容 |
| `AndroidAppBundle` | Android 是否输出 AAB |
| `DesktopDevelopmentBackend` | Windows/macOS/Linux 开发构建使用 `Mono` 或 `Il2Cpp`，默认 `Mono` |

桌面开发构建默认使用 Mono，便于未安装 IL2CPP 模块的机器快速验证。发布构建以及 Android、iOS、WebGL 构建始终使用 IL2CPP，必须在 Unity Hub 中安装对应平台模块。

版本与 Build Number 一旦提交到商店就不能复用。不要用覆盖旧目录的方式发布，推荐始终生成新的 `<version>-b<number>-<development|release>-<mono|il2cpp>` 目录，避免开发/发布或不同脚本后端互相覆盖。

## 3. 桌面平台

### Windows

开发构建：

```powershell
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development -DesktopDevelopmentBackend Il2Cpp
```

发布构建：

```powershell
./scripts/unity-build.ps1 -Target StandaloneWindows64
```

检查：

- 干净 Windows 机器能安装和启动；
- 无开发日志和调试入口；
- 存档位于预期持久化目录；
- 窗口化、全屏、分辨率切换和 Alt+F4 正常；
- 目标显卡、DirectX 配置和最低系统要求明确；
- 可执行文件旁完整保留所需数据文件。

### macOS

```powershell
./scripts/unity-build.ps1 -Target StandaloneOSX -Development
./scripts/unity-build.ps1 -Target StandaloneOSX
```

检查通用二进制或目标架构、签名、公证、公证票据、公证后的启动与更新、沙盒权限和最低 macOS 版本。正式上架需要在 macOS 上完成 Apple 要求的签名与公证流程。

### Linux

```powershell
./scripts/unity-build.ps1 -Target StandaloneLinux64 -Development
./scripts/unity-build.ps1 -Target StandaloneLinux64
```

需要在 Unity Hub 安装 Linux Build Support 和 IL2CPP。发布前在目标发行版验证图形驱动、音频后端、依赖库、权限、Steamworks 或其他平台 SDK，以及 Steam Deck 等目标设备。

## 4. Android

构建 APK：

```powershell
./scripts/unity-build.ps1 -Target Android
```

构建 AAB：在 Build Config 中启用 `AndroidAppBundle` 后执行同一命令。

发布签名环境变量：

```powershell
$env:UNITY_ANDROID_KEYSTORE_PATH = "C:\Secure\release.keystore"
$env:UNITY_ANDROID_KEYSTORE_PASS = "<keystore-password>"
$env:UNITY_ANDROID_KEY_ALIAS = "<key-alias>"
$env:UNITY_ANDROID_KEY_ALIAS_PASS = "<key-password>"
./scripts/unity-build.ps1 -Target Android
Remove-Item Env:UNITY_ANDROID_KEYSTORE_PASS
Remove-Item Env:UNITY_ANDROID_KEY_ALIAS_PASS
```

要求：

- Release 必须使用正式签名，不能依赖默认 debug keystore；
- 上传商店前核对签名证书指纹；
- CI 使用 Secret Store，不把密码写入仓库、日志或公开 PR；
- 在最低支持 Android 版本、ARM64 设备、不同 GPU 厂商设备上测试；
- 验证后台恢复、来电中断、权限拒绝、存储空间不足和离线启动；
- AAB 用于 Google Play；APK 用于侧载或相应商店，二者不可混用。

`Target Android -Development` 用于测试，不应作为正式发布产物。

## 5. iOS

```powershell
./scripts/unity-build.ps1 -Target iOS
```

设置 `UNITY_IOS_TEAM_ID` 可启用自动签名。自动签名仍要求本机具备正确的 Apple 账号、证书和 provisioning profile；没有 macOS 与 Apple 签名环境时只能生成 Xcode 工程，不能完成商店发布。

发布前在 Xcode 中确认：

- Team、Bundle Identifier、签名证书和 Profile；
- 部署版本、设备架构、Capabilities；
- 隐私描述、权限文案和 SDK 合规；
- Archive、符号文件和分发方式；
- TestFlight 与正式版本的崩溃监控。

## 6. WebGL

```powershell
./scripts/unity-build.ps1 -Target WebGL
```

WebGL 构建需要对应 Player 模块和 Brotli/Gzip 压缩模块。发布前检查：

- 服务端 MIME 类型、压缩文件响应头和缓存策略；
- 跨域隔离、线程、WebAssembly 和存储限制；
- Safari、Chrome、Firefox 与移动浏览器；
- 首次下载、加载进度、断网和低内存设备；
- 不支持 `System.Net.Sockets` 的传输不能进入 WebGL 产品；
- 服务端 API 的 HTTPS、CORS 和认证。

## 7. 构建产物与校验

默认目录：

```text
GameClient/Builds/<platform>/<version>-b<number>-<development|release>-<mono|il2cpp>/
GameClient/Builds/reports/
```

例如 Windows Mono Development 使用 `0.1.0-b1-development-mono`，IL2CPP Development 使用 `0.1.0-b1-development-il2cpp`。成功构建会生成：

- 玩家产物；
- 所选资源后端的内容构建错误会中止玩家构建；没有资源条目会给出 warning，正式产品必须配置实际内容；
- `<ProductName>-<target>-<variant>-<version>-b<number>.json`：目标、版本、Build Number、Development、ScriptingBackend、Unity 版本、大小、耗时、Commit SHA；
- `<artifact>.sha256`：文件型产物记录主文件哈希；目录型产物递归记录所有文件的相对路径哈希。

Windows PowerShell 校验文件型产物：

```powershell
$build = ".\GameClient\Builds\win-x64\0.1.0-b1-development-mono"
$manifest = Get-Content "$build\Common-Game-Frame.exe.sha256"
$expected = ($manifest -split '\s+')[0]
$actual = (Get-FileHash "$build\Common-Game-Frame.exe" -Algorithm SHA256).Hash
if ($actual -ne $expected) { throw "SHA-256 mismatch" }
```

Git Bash 校验文件型产物：

```bash
(cd "GameClient/Builds/win-x64/0.1.0-b1-development-mono" && sha256sum -c Common-Game-Frame.exe.sha256)
```

Git Bash 校验目录型产物。清单位于 `.app` 目录旁，条目路径相对 `.app` 根目录：

```bash
(cd "GameClient/Builds/macos/0.1.0-b1-development-mono/Common-Game-Frame.app" && \
  sha256sum -c "../Common-Game-Frame.app.sha256")
```

签名、公证、压缩或打包后处理改变任何产物文件后，必须重新生成并复核清单。iOS Framework、Android split APK、WebGL 数据和符号文件仍由对应打包工具或 CI 为每个上传文件单独生成清单。

## 8. 存档与协议兼容

每次发布必须确认：

- 新客户端能读取旧存档；
- 旧客户端遇到新存档时是明确失败，而不是静默损坏；
- 云存档和本地备份遵循同一 schema；
- 新字段有默认值；
- 旧存档迁移有自动化测试；
- 回滚客户端后旧存档仍可读。

使用 `ISaveService.RegisterMigration` 注册单向、可重复测试的迁移链。不要在读取时直接修改原文件；应先完成校验和反序列化，在适当保存点写回升级后的数据。

联机版本还要维护：

- 客户端最低/最高协议版本；
- 服务器兼容窗口；
- 房间和匹配版本；
- 断线重连语义；
- 回滚时客户端与服务端的兼容策略。

## 9. 资源内容发布与更新边界

`BuildResourceContent` 会按 `ResourceProviderConfig.Backend` 构建 Addressables 或 YooAsset 内容，并生成统一版本清单。产物位于：

```text
GameClient/Builds/ResourceContent/<Target>/<Backend>/
├─ resource-version.json
└─ <version>-b<build>-r<revision>/
   ├─ catalog_<version>-b<build>-r<revision>.json   # Addressables
   ├─ <PackageName>_<version>-b<build>-r<revision>.bytes  # YooAsset manifest
   ├─ <PackageName>_<version>-b<build>-r<revision>.hash   # YooAsset package hash
   ├─ <PackageName>.version                               # YooAsset version pointer
   └─ bundles...
```

统一清单字段如下；`Files` 中每项包含 `FileName`、`SizeBytes`、`Sha256`。

| 字段 | 约定 |
| --- | --- |
| `SchemaVersion` | 当前为 `1`，不兼容的 schema 直接拒绝 |
| `Backend` | `Addressables` 或 `YooAsset`，必须与客户端 provider 一致 |
| `PackageName` | 安全扁平包名，禁止路径分隔符、`..` 和非法文件名字符 |
| `Target` | 内容目标平台，必须与 Player 实际运行平台一致；Editor 校验时使用当前 active build target 对应的运行平台 |
| `Version` | 严格三段数字语义版本，无前导零、符号或区域数字 |
| `BuildNumber` / `Revision` | 正整数；排序优先比较 `Revision`，再比较 `BuildNumber`，最后比较语义版本 |
| `NativeVersion` | 固定为 `<Version>-b<BuildNumber>-r<Revision>`，后端按此不可变身份寻址 |
| `ContentPath` | 与 `NativeVersion` 相同的安全相对目录名 |
| `PublishedAtUtcTicks` | UTC 发布时间戳；仅用于审计，不参与相同内容判断 |
| `MinimumApplicationVersion` | 最低应用版本；Player 启动时检查，Editor 允许本地探针豁免 |
| `Required` | 是否必须更新；运行时仍要求业务显式决定下载和激活时机 |
| `MetadataFileName` | Addressables 为 `catalog_<NativeVersion>.json`；YooAsset 使用 SDK 命名（默认前缀为空时为 `<PackageName>_<NativeVersion>.bytes`） |
| `ManifestSha256` | metadata 文件原始字节的 SHA-256，不是清单文件自身或 SDK LocalHash |
| `DownloadSizeBytes` / `FileCount` | 全部文件字节数与数量，必须与 `Files` 汇总一致 |
| `Files` | 不可变目录内全部文件的扁平相对文件名、字节数和 SHA-256 |

同一 `Version/BuildNumber/Revision` 再次出现时必须具有相同内容；仅修改发布时间不算内容变化。发布流程和运行时会拒绝身份复用、哈希碰撞、目录穿越、未知 JSON 字段、重复字段和汇总不一致。

发布前检查：

- `Version` 是严格三段数字语义版本，`BuildNumber` 和 `ResourceContentRevision` 大于零；内容发布后不得覆盖同一不可变目录。
- `resource-version.json` 中的 `Backend`、`PackageName`、`Target`、`NativeVersion`、`ContentPath` 与当前构建一致。
- metadata 的 SHA-256、文件数量、总大小和每个文件的 SHA-256 由构建器从实际产物计算，不能手工伪造。
- CDN 同时保留 current manifest 和至少一个稳定版本目录；先上传不可变版本目录，最后原子切换 current manifest。
- `ResourceProviderConfig.Update` 的 `VersionManifestUrl` 指向 current manifest，`RemoteContentBaseUrl` 指向版本目录的父级，且两者不能带 fragment。生产环境要求 HTTPS；仅 Editor 允许 HTTP/file 本地测试。`MaximumManifestBytes`、`MaximumMetadataBytes` 和 `MaximumDownloadBytes` 分别限制 current manifest、catalog/manifest metadata 和单个发布目录总字节数，默认值为 `2 MiB`、`64 MiB` 和 `4 GiB`。
- 服务端正确处理 MIME、缓存、CORS、范围请求和错误响应；清单与内容路径应使用同一次发布快照，避免 current 已切换但版本文件尚未完整上传。

运行时会检查后端、包名、平台、最低应用版本、版本身份、扁平文件名、metadata 哈希、总量和逐文件 SHA-256。`ResourceUpdateService.UpdateAsync` 串行完成检查、下载和激活；下载不会提前切换线上 catalog/manifest。激活前等待在途资源加载结束，持久化 Active/Previous 后再调用后端；失败时尝试回滚，回滚也失败会保留目标持久化意图并抛出聚合异常。正常下载禁止降级，`RollbackAsync` 只回退到已记录的 Previous。缓存清理保护 Active、Previous、Available 和 YooAsset 内置 Initial 版本；Addressables 受保护 catalog 缺失时会中止清理。YooAsset `3.0.7` 的公开 API 不能按任意保留版本集合安全淘汰 bundle，当前清理只删除 `ManifestFiles` 中已知且未受保护的 manifest/hash，不回收 bundle 数据，也不删除未知缓存；发布容量规划必须为保留的 bundle 缓存预留空间。

激活采用两段式持久化：先写入带 `PendingActivation` 标记的 `Active/Previous`，后端激活成功后再清除标记。启动时若发现该标记，说明上次激活没有完成，服务会恢复 `Previous`（没有则使用内置内容）并把结果写回状态文件，不会再次尝试未完成的目标版本。启动恢复失败时回到内置内容并清空状态；启动恢复被取消时保留磁盘状态，下次启动重试。服务对外返回、对内保存以及传给后端的清单都是深拷贝，调用方修改清单对象不会影响已记录的发布。

版本清单和 Addressables catalog 由框架直接请求，不使用 UnityWebRequest 的自动重定向：每一跳都重新执行 URL 校验，HTTPS 不能重定向到 HTTP，最多 5 跳。bundle 以及 YooAsset 的 manifest/hash 由各自 SDK 下载，重定向行为取决于 SDK，不受这条策略约束，CDN 不应对这些路径返回降级重定向。YooAsset 在 Android 上保留 `jar:file:` 形式的 StreamingAssets 路径；多个版本共享同名不可变文件时保留首个版本的下载路径，失败的准备不会改写正在使用版本的路由。Addressables 内容构建要求 Editor 的 active build target 与清单 `Target` 一致，否则直接失败。

Addressables 托管更新在 Editor 中只支持 `Use Existing Build` 播放模式或玩家包。`Use Asset Database` 模式下 AssetDatabase 定位器始终排在所有 catalog 之前，激活后的版本不会生效，因此准备、恢复和带准备的回滚会直接抛出 `NotSupportedException`，资源加载仍按 AssetDatabase 内容工作。播放模式保存在 `Library/AddressablesConfig.dat`，不随设置资产提交，每台机器需要单独切换并先构建一次本地内容。

Addressables 会在下载前、进度循环和完成时复核 SDK 报告的总量与已下载字节。YooAsset `3.0.7` 的 downloader 没有接收层硬限流回调，因此只能在下载前、进度循环、完成时以及取消后检查声明大小和 SDK 计数；`MaximumDownloadBytes` 对 YooAsset 不能作为网络传输层的严格硬上限。两个后端都会在读取或下载 metadata 前执行 `MaximumMetadataBytes` 检查。

验收必须覆盖新装、覆盖升级、已有缓存、离线启动、下载中断、磁盘写入失败、激活失败、回滚、缓存清理和目标设备存储权限。当前清单请求采用整体重试，不提供应用层 HTTP Range 断点续传协议；后端 SDK 的 bundle 缓存行为不能替代端到端断网验证。Addressables 当前托管内容更新契约使用单一 content catalog；原始 catalog 使用框架 SHA-256 校验，bundle 完整性主要由 Addressables 的 Hash128/CRC 缓存机制保证，尚未实现直接读取缓存文件逐字节验证清单中的 bundle SHA-256。YooAsset 的准备和缓存清理在 Editor 中明确不支持，需要使用 Development Player；内置版本 manifest/hash 会在回滚前从 StreamingAssets 校验并按需原子恢复。启用托管更新的 YooAsset WebGL 构建会明确失败，应改用 Addressables 或暂不启用该更新路径。

资源更新只覆盖 TextAsset、Prefab、Scene、AudioClip 等数据内容。Shader 变体若被打入内容包可随 bundle 更新，但 C# 程序集、DLL、原生插件以及 `Frame.Editor.HotUpdate` 的代码包仍走各自发布流程；iOS/Android 商店对可执行代码更新有独立限制。不要假设替换 catalog/manifest 就能修改脚本逻辑。

## 10. 灰度与监控

建议流程：

1. 内部测试；
2. 小范围灰度；
3. 扩大比例；
4. 全量。

至少监控：

- 启动成功率和启动耗时；
- 崩溃、ANR、系统 kill；
- 主版本与最低支持版本分布；
- 加载失败、资源缺失和下载失败；
- 登录、支付、关卡进入等关键路径成功率；
- FPS/P95、内存、设备温度；
- 存档损坏和迁移失败；
- 网络错误、延迟和重连成功率。

告警阈值按业务基线制定，保留上一个稳定版本作为对照。

## 11. 回滚

### 客户端回滚

1. 停止当前比例的发布。
2. 保留事故版本的构建报告、日志、崩溃符号和性能报告。
3. 回退到上一个已签名、已验收的构建。
4. 验证新安装和覆盖升级路径。
5. 通知客服和运营，明确影响版本与时间。

客户端回滚不会自动删除新客户端已经写入的存档。若新版本改变了 schema，必须先验证旧客户端对迁移后存档的读取策略。

### 服务端回滚

1. 冻结部署，保留数据库和配置快照。
2. 先回退无状态服务，再回退数据库变更。
3. 数据库采用向前兼容迁移，不在回滚时执行破坏性 Down 迁移。
4. 恢复上一个协议兼容窗口。
5. 验证登录、匹配、存档和支付幂等性。
6. 持续观察错误率和延迟，再恢复灰度。

### 资源内容回滚

1. 保留上一个 catalog/manifest 和对应内容版本，并确认 current manifest 未删除稳定目录。
2. 客户端调用 `IResourceUpdateService.RollbackAsync`；服务会按允许降级的路径重新准备 Previous，再执行与正向激活相同的事务门禁。
3. 后端回滚成功后，current manifest 指回稳定版本；若必须由服务端强制所有客户端回退，只切换 current manifest，并保留客户端本地状态回滚入口。
4. 清理缓存时仍保护 Active、Previous、Available；不要直接删除 SDK 缓存目录或未知文件。
5. 验证冷启动、已有缓存、离线场景和回滚后再次升级；若脚本版本变化，只能回退客户端，不能只回退资源内容。

## 12. 发布记录模板

每次发布保存以下信息：

- 产品、版本、Build Number、Commit SHA；
- Unity 版本、目标平台、构建配置；
- 测试结果和验收人；
- 目标设备性能报告；
- 产物 SHA-256；
- 签名证书指纹；
- 服务端版本和协议版本；
- 存档 schema 版本；
- 发布时间、灰度比例、负责人；
- 已知问题和回滚版本。

## 13. CI 说明

`.github/workflows/unity-validation.yml` 当前执行：

- `node scripts/validate-packages.mjs`：包名、版本、本地依赖、程序集引用、项目/包程序集隔离和循环依赖门禁；
- EditMode 与 PlayMode 测试、Library 缓存和测试报告上传；
- Windows Mono 与 IL2CPP Development Build 使用独立矩阵、缓存和 artifact，并限制为单并发；
- 手动触发时可追加 Android 与 WebGL Development Build；
- `allowDirtyBuild: false`，不在 CI 中接受版本策略造成的仓库修改。

每个 Unity 作业从 Secret 读取 `UNITY_LICENSE`、`UNITY_EMAIL`、`UNITY_PASSWORD`；Professional 许可额外使用 `UNITY_SERIAL`。工作流按仓库串行运行，避免不同分支并发激活同一许可证。Fork PR 默认无法读取这些 Secret，需要维护者批准的受信 Runner 或自有许可方案。

生产 CI 还应增加：

- Package 引用工程的最小构建矩阵；
- iOS/macOS 及签名、公证流程；
- 代码规范、资源分析和发布审批；
- 签名 Secret、产物保留策略和自动发布清单。

CI 的 Unity Personal 许可证只适用于其许可条款允许的场景。正式团队流水线应使用团队许可和受控 Runner。
