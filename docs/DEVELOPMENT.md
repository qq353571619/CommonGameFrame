# 从零开发指南

本指南以 Unity `6000.6.8f1` 为例，说明从打开工程到完成第一个可运行版本的过程。示例默认使用 Windows，其他平台只是切换 Build Target 和平台适配层。

## 1. 准备环境

- Unity Hub 与 Unity `6000.6.8f1`。
- Windows 发布构建以及 Android、iOS、WebGL 构建需要安装对应 IL2CPP 模块；桌面开发构建默认使用 Mono。
- Git、PowerShell 7 或 Windows PowerShell 5.1。
- 如果要发布移动端，提前准备开发者账号、证书和测试设备。

确认工程版本：

```text
GameClient/ProjectSettings/ProjectVersion.txt
```

包版本记录在：

```text
GameClient/Packages/manifest.json
GameClient/Packages/packages-lock.json
```

不要把个人许可证、签名密钥、`.env` 或平台证书提交到仓库。

## 2. 首次打开与导入

1. 使用 Unity Hub 添加 `GameClient` 目录。
2. 使用 `6000.6.8f1` 打开，等待 Package Manager 解析完成。
3. 等待 C# 编译和资源导入结束，确认 Console 没有编译错误。
4. 打开 `Common Frame > Resources`，选择 Addressables 或 YooAsset 并安装；窗口会写入 `Assets/_Project/Resources/ResourceProviderConfig.asset`，编译后自动准备所选后端。未安装时分别安装 Addressables `5.0.0` 或通过 OpenUPM 安装 YooAsset `3.0.7`；已安装的受支持版本会直接复用。
5. 在 Project Settings 中确认公司名、产品名、应用标识和默认分辨率。

Addressables 配置可能生成 `Assets/AddressableAssetsData`，YooAsset 配置会生成 `Assets/BundleCollectorSetting.asset`。这些是项目配置，应纳入版本管理；`Library`、`Temp`、`Logs`、`Builds` 不应纳入版本管理。

## 3. 生成启动资产

依次执行：

1. `Common Frame > Generate Bootstrap Scene`
2. `Common Frame > Module Catalog`
3. 在模块窗口选择需要的模块，点击 `Save Catalog`
4. 再执行一次 `Common Frame > Generate Bootstrap Scene`
5. `Common Frame > Validate Project`

生成位置：

| 资产 | 路径 | 用途 |
|---|---|---|
| 模块目录 | `Assets/_Project/Config/ModuleCatalog.asset` | 决定运行时启动哪些模块 |
| 启动场景 | `Assets/_Project/Scenes/Bootstrap.unity` | 挂载 `CommonBootstrap` |
| 构建配置 | `Assets/_Project/Config/CommonBuildConfig.asset` | 版本、应用标识、输出目录 |

`Bootstrap.unity` 是唯一进入 Build Settings 的场景。后续菜单、关卡和加载场景通过所选资源后端加载，不直接堆进 Build Settings。

## 4. 建立第一个菜单场景

1. 新建 `Assets/_Project/Scenes/Menu.unity`。
2. 添加 `Main Camera`；使用框架 UI 时不要再手动创建 `EventSystem` 或面板 `Canvas`，它们由所选 UI 适配器管理。仅制作传统静态原型时才直接添加 `Canvas` 和基础 UI。
3. Addressables：在 Groups 中将场景标为 Addressable，地址使用 `Menu`；YooAsset：将场景放入 `Assets/_Project` 的收集目录，默认按文件名生成地址 `Menu`。
4. 不要把它加入 Build Settings；所选后端会把它作为数据内容构建，启动场景仍只保留 `Bootstrap.unity`。

地址、Group、Label 和加载方式属于资源配置。推荐按功能划分 Group，例如 `UI`、`Audio`、`Scenes`、`Gameplay`，避免所有内容进入一个巨大的 bundle。Addressables Group 必须包含构建 Schema（通常为 `BundledAssetGroupSchema`）；没有 Schema 的分组会被项目校验拒绝，避免生成不含资源地址的 catalog。

## 5. 运行第一个玩法闭环

工程已经包含 `Game.Sample` 入口，位于 `Assets/_Project/Scripts`，并注册在默认模块目录中。直接点击 Play 即可看到示例界面：

- `Earn +10` 通过 `IEconomyService` 增加金币；
- `Save` 将金币和累计收益写入本地存档；
- `Load` 重新读取并校验存档；
- `Esc` 或语言按钮在 `en` 与 `zh-Hans` 之间切换；
- 有未保存修改时，模块关停会执行一次尽力保存；存档损坏时不会自动覆盖原文件。

示例存档位于 `Application.persistentDataPath/Saves/sample-profile.json`。界面由代码生成，不依赖额外预制体或资源后端条目，适合先验证内核、输入、本地化和存档是否真正串通。

`SampleGameSession` 只维护示例档案和操作状态；`SampleGameModule` 负责组合服务与生命周期；`SampleGameView` 负责 UGUI 展示。扩展正式游戏时，应将玩法规则、UI 和资源分别拆到独立程序集，不要把战斗公式或关卡逻辑继续放进启动模块。

## 6. 按需接入基础设施

### UI

`Frame.UI` 是与渲染后端无关的 UI 核心，`Frame.UI.UGUI` 和 `Frame.UI.FGUI` 只提供适配器。通过 `Resources/UIBackendConfiguration` 选择一个后端，项目中不要同时实例化两种后端。面板和组件是普通 C# 类，不再继承 `MonoBehaviour`；UGUI 面板继承 `UGUIPanel`，FairyGUI 面板继承 `FGUIPanel`，两者都继承后端无关的 `UIPanel`。

层级列表只由 `UIBackendConfiguration.Settings.Layers` 定义；`DefaultPanelLayer` 与 `DefaultWidgetLayer` 必须引用其中的 `Id`，框架启动时会校验。业务显式指定 `UIPanelOptions.Layer` 或 `UIWidgetOptions.Layer` 时同样使用配置中的 `Id`，不再维护另一套固定层级常量。

```csharp
var ui = CommonKernel.Instance.Resolve<IUIService>();
await ui.PushAsync<MainMenuPanel>("UI/MainMenu", new UIPanelOptions
{
    CachePolicy = UICachePolicy.CacheInstance,
    Factory = host => new MainMenuPanel()
});
```

普通 Push 会停用上一个面板；`PushModalAsync` 保留底层画面和激活状态，但禁用其交互；`RequestBack` 处理返回语义。`OnCreate`、`OnEnable`、`OnDisable`、`OnDestroy` 由框架统一驱动，入池实例另触发 `OnRecycle`；父级先创建/启用，子级先停用/销毁。面板另支持打开、关闭、揭示、焦点和返回回调。默认关闭即销毁，业务可通过 `UICachePolicy` 特性或单次 `UIPanelOptions.CachePolicy` 决定缓存或入池，框架不会自行决定业务对象的复用策略。

气泡、血条、飘字等非面板 UI 使用 `IUIWidgetService`，按 owner 成组管理，不进入面板栈。世界空间 UGUI 组件使用 `World` 层并跟随 `WorldPosition`：

```csharp
var healthBar = await ui.Widgets.SpawnAsync<HealthBarWidget>("UI/HealthBar", owner, new UIWidgetOptions
{
    Layer = "World",
    WorldPosition = () => target.position
});
ui.Widgets.ReleaseByOwner(owner);
```

`World` 是 World Space Canvas，使用 `UIBackendSettings.WorldCamera` 或 `Camera.main`。FairyGUI 的世界空间组件需要项目提供容器渲染适配器。接入 FGUI 时，需要先安装 FairyGUI SDK、定义 `FAIRYGUI_SDK`、初始化 `Stage/GRoot`，并在 UI 模块启动前注册 `IFGUIPackageProvider`；随后在 `UIBackendConfiguration` 中选择 `FGUI`。`UIController`、`MVPPresenter`、`UIViewModel` 和绑定工具都是可选的 MVC/MVP/MVVM 模板，业务可按复杂度选用。

### 输入

创建或编辑 `Project Settings > Input System Package` 中的 project-wide actions。至少定义：

- `Gameplay` Action Map：移动、确认、取消、暂停；
- `UI` Action Map：导航、提交、返回；
- 对应的 KeyboardMouse 和 Gamepad binding。

进入玩法时调用 `IInputService.SwitchMap("Gameplay")`，进入菜单时切换到 `"UI"`。绑定属于项目输入资产，不硬编码在框架中。

### 音频

将 `AudioClip` 注册到所选资源后端，地址保持与调用一致。播放 API 是异步的，业务应等待资源加载完成，不再直接创建长期存在的 `AudioSource`：

```csharp
var audio = CommonKernel.Instance.Resolve<IAudioService>();

var confirm = await audio.PlayAsync("Audio/UI/Confirm", AudioChannel.UI);
var explosion = await audio.PlayAtAsync("Audio/Sfx/Explosion", transform.position, AudioChannel.Sfx);
var music = await audio.PlayMusicAsync("Audio/Music/Menu", loop: true);

// 业务不再需要时停止；Dispose/Stop 会释放对应的资源句柄。
confirm.Stop();
```

通道包括 `Music`、`Sfx`、`UI`、`Voice`、`Ambient`，控制方法可以一次传入组合标志，播放方法只接受单个通道。`PlayAtAsync` 创建 3D 音源，音乐必须使用 `PlayMusicAsync` 或不带位置的 `PlayAsync`。

需要在首次启动内核前调整预算时，修改 `AudioModule.DefaultOptions`；服务创建时会快照配置，之后修改原对象不会影响已创建的实例：

```csharp
AudioModule.DefaultOptions.MaxActiveVoices = 32;
AudioModule.DefaultOptions.MaxVoicesPerChannel = 16;
AudioModule.DefaultOptions.RetainedSourcesPerChannel = 8;
AudioModule.DefaultOptions.MaxPendingOperations = 64;
AudioModule.DefaultOptions.MaxConcurrentPreloads = 8;
AudioModule.DefaultOptions.ChannelVoiceLimits = new Dictionary<AudioChannel, int>
{
    [AudioChannel.Music] = 1,
    [AudioChannel.Sfx] = 16,
    [AudioChannel.UI] = 8,
    [AudioChannel.Voice] = 4,
    [AudioChannel.Ambient] = 8
};
```

优先级范围为 `0` 到 `255`，越大越重要，默认音乐、语音、UI、音效、环境声依次为 `255`、`220`、`200`、`128`、`64`。通道或全局预算满时，只允许抢占同一通道中严格更低优先级的声音；仅全局预算满时，可以抢占严格更低优先级的非音乐声音。没有可抢占对象会抛出 `AudioVoiceLimitException`，不会静默丢弃，因此高频音效应实现自己的采样/节流策略。启动新音源采用事务顺序：先准备并校验音源、选定旧音源，再启动新音源，最后停止旧音源；准备失败时不会提前破坏当前声音。

音乐采用“最新请求获胜”：新请求会取消旧请求，加载可以并发进行；请求替换、当前身份检查和音源启动在同一状态锁保护下完成，并在真正播放前再次校验取消状态。新音乐成功加载并启动后才停止旧音乐，加载失败或请求被取消时旧音乐继续播放。取消回调在生命周期锁外执行，允许回调安全关停服务。普通播放受调用方取消令牌控制；服务关停会取消挂起加载，已完成加载但迟到启动的句柄会被释放。

`AudioService` 必须在 Unity 主线程构造；Unity 运行时会自动登记主线程，`KernelDriver` 也会校验身份。脱离 Kernel 的独立宿主应在带 Unity 同步上下文的主线程调用 `MainThread.Initialize()`；后台线程不能注册或执行 `MainThread.Pump()`。`SetVolume`、`SetMuted`、`SetMixerGroup`、`Pause`、`StopAll` 和播放句柄的 Unity 操作只能在主线程调用。`PlayAsync`、`PlayAtAsync`、`PlayMusicAsync` 可以从后台线程发起，服务会把 Unity 操作调度回主线程。`AudioMixerGroup` 由项目资源提供，设置后会同时影响该通道的现有和未来音源。

`Pause` 会记录通道暂停状态，之后开始或仍在加载的声音也保持暂停。`StopAll` 会使对应通道内已开始的播放和挂起请求失效；例如只停止 `Sfx` 不会取消音乐。通道用位标志组合，但具体停止行为由服务保证。

`PreloadAsync` 按地址去重并限制同时加载数量，成功后保留资源后端根句柄供后续播放复用；每次播放获取独立子租约，停止声音只释放子租约，最后一个引用消失或服务关停时才释放根句柄。因此它是服务生命周期内的音频缓存，不等于 `ResourceService.PreloadAsync` 的即时释放预热。`MaxPendingOperations` 限制挂起播放/加载操作，超限会抛出 `AudioOperationLimitException`；`MaxConcurrentPreloads` 限制并发预热。`Stats` 提供活跃/池化声音、挂起操作、已预热音频、播放/停止、上限拒绝、抢占和预热计数，用于诊断；池只复用 `AudioSource`，不替代资源后端缓存。应用失焦或进入后台时是否静音/降低音量由产品策略决定，可在应用状态回调中调用 `Pause` 或 `SetMuted`。

生产验收还需使用真实 Addressables 或 YooAsset 音频条目、AudioMixer、目标设备以及实际暂停/恢复流程验证；Editor 回归和 C# 编译不能替代听感、原生内存与设备性能验收。

### 资源内容更新

`ResourceModule` 会自动注册 `IResourceUpdateService`。先编辑 `Assets/_Project/Resources/ResourceProviderConfig.asset` 的 `Update`：启用更新、填写 current manifest URL、内容根 URL、并发数、重试、超时以及清单、metadata 和发布总量上限；`CheckOnInitialize` 只检查并报告，不会自动下载或激活。未启用时，更新接口会返回 `Disabled`，资源服务仍按内置内容启动。Editor 按当前 active build target 校验清单的 `Target`，Player 按实际运行平台校验，避免本地探针误用 `Editor` 平台清单。

```csharp
var updates = CommonKernel.Instance.Resolve<IResourceUpdateService>();

var check = await updates.CheckForUpdatesAsync();
if (check.HasUpdate)
{
    var download = await updates.DownloadAsync(check.Manifest);
    var activated = await updates.ActivateAsync(download.Manifest);
}

// 需要一步完成时使用 UpdateAsync；回退只使用服务记录的 Previous。
var snapshot = updates.Snapshot;
if (snapshot.CanRollback)
    await updates.RollbackAsync();
```

构建客户端时会同时生成 `Builds/ResourceContent/<Target>/<Backend>/resource-version.json` 和 `<version>-b<build>-r<revision>/`。上传时先传完整不可变目录，最后切换 current manifest。发布、校验和回滚约定见 [构建、发布与回滚](RELEASE.md#9-资源内容发布与更新边界)。

本地开发可把 manifest URL 和内容根 URL 指向 Editor 可访问的 HTTP/file 地址；生产构建拒绝非 localhost 的 HTTP。Addressables 的托管更新在 Editor 中需要把播放模式切到 `Use Existing Build` 并先构建一次本地内容；默认的 `Use Asset Database` 模式会以 `NotSupportedException` 拒绝准备与激活，普通资源加载不受影响。YooAsset 的远端准备与缓存清理需要 Development Player，不能只在 Editor PlayMode 验证；启用托管更新的 YooAsset WebGL 构建会明确拒绝。由于 YooAsset `3.0.7` 公开 API 无法安全按多个保留版本淘汰 bundle，当前 `ClearCacheAsync` 只精确清理已知且未受保护的 manifest/hash，bundle 数据和未知缓存会保留，容量规划必须考虑这一边界。YooAsset downloader 不提供接收层硬限流，`MaximumDownloadBytes` 只能通过声明值、SDK 计数和取消进行观测约束，不能视为严格网络硬上限。资源更新只更新数据内容，不替代代码热更新或原生插件发布。

### 存档

业务层依赖 `ISaveService`，保存对象使用 `JsonUtility` 可序列化的普通 C# 类型：

```csharp
var save = CommonKernel.Instance.Resolve<ISaveService>();
await save.SaveAsync("slot-1", profile, schemaVersion: 1);
var loaded = await save.LoadAsync<PlayerProfile>("slot-1", schemaVersion: 1);
```

存档写入包含元数据和 SHA-256，并原子替换单文件；旧版 payload 加 `.meta.json` 的双文件格式仍可读取，在下次保存、备份或恢复时升级为当前单文件格式。读取时先校验格式、UTF-8、元数据一致性和完整性，再按注册的迁移链升级；迁移失败会抛出带槽位及版本信息的 `SaveMigrationException`。显式备份保留两代，恢复时会跳过损坏的新备份并尝试上一代。

`SaveServiceOptions.MaxFileBytes` 默认限制为 16 MiB，保存和读取分别在写入前、分配文件缓冲区前生效；超限抛出 `SaveSizeLimitException`。槽位只接受 1–64 个可移植字符，并拒绝路径分隔符、Windows 设备名、末尾点和 `.meta` 后缀。`JsonUtility` 仍要求 Unity 可序列化的 DTO；需要多态、复杂字典或跨版本字段控制时，应注入自定义 `IJsonSerializer` 并保持保存/读取两端实现一致。

加密不是默认行为。需要保密性和认证时，可注册 `AesCbcHmacSaveCrypto`：它要求 32 字节主密钥，使用 AES-256-CBC/PKCS7 和 HMAC-SHA256 的 encrypt-then-MAC 组合，以随机 IV 加密，并将槽位与 schema 版本绑定到认证数据。密钥必须由应用的安全存储方案提供，不能硬编码或写入存档；适配器释放时会清零派生密钥。注入的加密器由注册方持有，`SaveService` 不会代替调用方释放它。

`SaveService` 实现 `IDisposable` 和 `IAsyncDisposable`。直接使用它的宿主应在退出时 `await DisposeAsync()`，以取消挂起操作并等待其排空；`DataModule` 已在关停时执行该流程。槽位锁仅在当前进程内有效，多进程同时写入同一存档目录时必须由应用提供文件锁或限制为单写进程。本地备份与主存档处于同一故障域，不能替代云端或外部版本管理；需要防回滚时应在可信外部状态保存版本号。

### 本地化

创建 `LocalizationCatalog`，为 `en`、`zh-Hans` 等 locale 添加键值。启动模块或配置模块调用 `AddCatalog`，然后 `SetLocale`。缺失键会按 `SetFallbackChain` 配置的顺序回退，并输出一次诊断；当前实现的基础复数规则仅区分 `key.one` 与 `key.other`，不是完整 CLDR。

### 配置表

`Frame.Config` 使用 `ConfigCatalog` 描述 JSON 与生成脚本的映射。默认目录位于 `Resources/ConfigCatalog.asset`，可通过 `Common Frame > Config Catalog` 编辑和校验。路径填写资源键，例如 `Config/item_tbitem`，不包含 `Assets/` 前缀；`.json` 后缀可省略。Addressables 或 YooAsset 中的 TextAsset 同样通过 `IResourceService` 加载。

Luban 单表示例：

| 字段 | 值 |
|---|---|
| `Name` | `Item` |
| `JsonPaths` | `Config/item_tbitem` |
| `TableTypeName` | `item.TbItem` |
| `TableAssemblyName` | 生成代码所在程序集，例如 `Game.Config` |
| `ImporterId` | `Luban` |

如果配置为 `cfg.Tables`，把聚合加载所需的全部 JSON 放进同一个条目的 `JsonPaths`，否则生成的 loader 请求未配置文件时会明确失败。该模式会调用生成代码的引用解析，适合存在跨表引用的配置。Luban 项目需提供 `cs-simple-json + json` 生成代码及其 SimpleJSON 运行时；Config package 本身不绑定具体 Luban DLL 或 JSON 库。

自定义格式实现 `IConfigTableImporter`，返回 `definition.TableType` 的实例。目录中的 `ImporterTypeName` / `ImporterAssemblyName` 支持无参数构造，`ImporterId` 必须与实现的 `Id` 一致；也可在加载前用 `ConfigService.RegisterImporter` 注册带状态的实例。仅通过字符串反射访问的生成根类型和自定义导入器要用 `[UnityEngine.Scripting.Preserve]` 保留；聚合 `Tables` 的 JSON loader 泛型委托还需要目标 IL2CPP 构建验证，必要时用 `link.xml` 保留泛型实例。

```csharp
var configs = CommonKernel.Instance.Resolve<IConfigService>();
var items = configs.GetTable<item.TbItem>();
var global = configs.GetTable("Global");
await configs.LoadAsync(); // 重载；失败时继续使用旧快照
```

启动时所有表成功后才发布快照。重复名称/类型、非法路径、缺失资源、未知导入器、导入返回错误类型都会被拒绝；已加载服务释放后不可继续加载。

### 网络

默认 `NetworkModule` 注册离线 Loopback，适合本地测试和协议单元测试。`CompositeTransportFactory` 可按端点选择 TCP、UDP、WebSocket 或 Loopback；TCP 与 WebSocket 限制帧大小和接收队列容量，UDP 保留数据报边界并在队列满时丢弃新数据报。内置 32 字节大端消息头包含协议版本、消息 ID、序号、标志、关联 ID 和扩展头长度；业务可通过 `INetworkMessageCodec` 替换头/body 格式，也可用 Protobuf 适配器序列化 body。`NetworkSession` 提供心跳帧过滤、接收超时，以及基于 `INetworkTransportFactory` 的有限次指数退避重连；`TcpTransportFactory` 每次创建新连接，而复用单实例的 `SingleTransportFactory` 不适合自动重连。

TCP、UDP 和 WebSocket 在 WebGL 下当前明确不支持，需使用平台专用传输或后续补充 WebGL 适配。网络层不包含账号认证、协议握手、服务器实现、可靠序号、预测和回滚，也不提供自定义 TLS 证书或客户端证书配置。生产联机仍需实现会话恢复、幂等重放和应用状态同步，不能把“TCP 已重连”当成游戏状态已经恢复。

## 7. 日常开发工作流

推荐每个功能按以下顺序开发：

1. 确定功能边界和它依赖的程序集。
2. 创建独立 package 或项目功能 asmdef。
3. 先定义对外接口和资源地址约定。
4. 实现功能，补充 EditMode 测试。
5. 需要启动时创建模块并加入目录；纯功能模块可以不实现 `IModule`。
6. 在真实场景验证资源加载、关闭、暂停恢复和退出清理。
7. 在目标设备采样性能，不只在编辑器判断。

不要把所有功能都塞进 `Game.Client`。程序集越小，删除、替换和并行开发越安全。

## 8. 测试

运行全部 EditMode 测试：

```powershell
./scripts/unity-test.ps1 -TestPlatform EditMode
```

运行 PlayMode 测试：

```powershell
./scripts/unity-test.ps1 -TestPlatform PlayMode
```

结果 XML 位于仓库根目录 `artifacts`，文件名包含测试模式、毫秒时间戳和进程 ID；脚本会拒绝缺失、无法解析、空结果或含失败的 XML。测试至少覆盖：

- 模块依赖顺序、缺失依赖、循环依赖；
- 服务单例和释放顺序；
- 事件退订；
- 存档往返、损坏、迁移、非法槽位、大小限制、关停排空与加密篡改；
- 资源句柄释放、严格版本解析与排序、清单身份/哈希/总量校验、激活失败回滚、持久化意图、幂等激活、显式下载缓存保护、激活门禁、回滚、不可变发布和非法路径；
- UI 弹栈和模态恢复；
- 暂停、失焦、恢复和退出；
- 网络帧的取消、断开、超时、队列背压和重连；
- 基础设施在空闲与挂起操作两种状态下的同步/异步释放；
- 音频最新请求取消、检查后替换竞态、关停迟到加载、音乐启动失败保留旧曲、全局/通道声音预算、低优先级抢占、音乐保护、默认优先级、池容量、配置快照、预热释放与主线程构造/调用边界；
- 文件型/目录型构建产物校验和；
- 项目示例会话的并发 Save/Load、取消和 Dispose 竞态；这些用例属于项目 `Game.Client.Tests`，可复用 Tests 包不引用 `Game.Client`。

CI 失败时查看 XML 和 `GameClient/Logs/CI` 下的日志，不要只看最后一个 Unity 退出码。

## 9. 构建第一个版本

先生成模块目录和启动场景，再在 `Common Frame > Resources` 确认所选后端及配置，然后执行：

```powershell
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development
```

构建配置中的 `BuildResourceContent` 默认开启，玩家构建会按所选后端自动准备、校验并生成资源内容；切换后端时，UI、场景和音频的地址需要按新后端重新登记。

构建配置默认生成在 `Assets/_Project/Config/CommonBuildConfig.asset`。桌面开发构建默认使用 Mono；如需验证 IL2CPP，可传入 `-DesktopDevelopmentBackend Il2Cpp` 并安装对应模块。发布构建始终使用 IL2CPP。发布前至少修改：

- `ProductName`
- `Version`
- `BuildNumber`
- `ApplicationIdentifier`
- `OutputRoot`

构建产物、JSON 构建报告和 SHA-256 校验文件位于：

```text
GameClient/Builds/
├─ win-x64/<version>-b<number>-<development|release>-<mono|il2cpp>/
├─ reports/
└─ ...
```

完成开发、性能、存档兼容和平台验收后，进入 [构建、发布与回滚](RELEASE.md)。

## 10. 当前验证基线

验证日期：2026-11-30，Unity `6000.6.8f1`。本轮资源与 UI 层级验证在隔离 Unity 副本中完成：

- 包治理通过：15 个 package、28 个程序集，包含项目/包程序集隔离检查；公共资源与 Editor 包不强制依赖任一资源后端；
- 资源核心筛选 EditMode 测试 6/6 通过，结果保存在 `artifacts/unity-probe-resource-editmode-2.xml`；
- Addressables `5.0.0` 与 YooAsset `3.0.7` 双后端 PlayMode 测试 6/6 通过，覆盖真实资源、预制体实例、场景、取消、缺失键、重复释放/卸载、YooAsset 同包并发初始化和共享包生命周期，结果保存在 `artifacts/unity-probe-dual-backend-playmode-3.xml`；
- 单后端隔离验证通过：仅 Addressables 时 2 项通过、3 项跳过，仅 YooAsset 时 3 项通过、2 项跳过；可选程序集不会要求同时安装两个后端；
- 两个后端的内容构建均通过；Addressables 会拒绝没有构建 Schema 的分组，YooAsset 使用独立临时输出目录避免同版本历史产物阻塞重复构建；
- Addressables 与 YooAsset 的 Windows Mono 玩家均构建并实际运行通过，文本资源、预制体实例、场景加载/卸载、句柄清理和 YooAsset 并发初始化探针通过；日志为 `artifacts/unity-probe-mono-player-2.log` 与 `artifacts/unity-probe-yooasset-mono-player-2.log`；
- 本轮真实双后端 PlayMode 探针 2/2 通过，覆盖在途取消、预取消、缺失键、真实资源/预制体/场景、幂等释放，以及 YooAsset 立即取消实例化和 additive scene 后的迟到完成清理；日志为 `artifacts/resource-backend-late-completion-validation.log`；
- YooAsset provider 生命周期回归通过，使用独立包隔离自动启动内核的默认包，覆盖同 provider 并发初始化、跨 provider 同包共享初始化与引用释放、并发销毁共享完成、初始化取消后重试、初始化中关停和在途加载中关停；每次关停后均确认包注册已清理，日志为 `artifacts/resource-backend-lifecycle-validation.log`；
- UI 层级配置统一后的 24 项真实 UGUI EditMode 回归全部通过，覆盖自定义默认面板/Widget 层级、默认层级缺失校验、`CanvasGroup` 销毁/重建与关闭竞态，结果保存在 `artifacts/unity-ui-layers-validation-1.txt` 与 `artifacts/unity-ui-layers-validation-1.log`；73 项本地化/示例会话/存档/加密/构建校验和回归沿用此前通过基线。
- Frame.Net 生产化改造后的 38 项直接 Editor 探针全部通过，覆盖内置/自定义消息头、Protobuf 真实往返、TCP 分帧与背压、UDP 数据报与队列溢出、WebSocket 握手/二进制帧/分片重组、心跳、连接超时和重连；隔离 Unity 项目编译通过，日志为 `artifacts/frame-net-direct-probe-10.log`。该结果来自直接执行同一批 NUnit 用例和真实传输探针，不是标准 TestRunner 全量结果；WebGL、IL2CPP、目标设备和生产服务器联调未验证。
- Audio 运行时 C# 编译 0 错误（保留 3 项既有 `MSB3274` 框架版本警告）；隔离 Unity 项目中的 32 项 Audio/MainThread 回归通过，覆盖音乐并发/取消、检查后替换竞态、关停迟到加载、新音源启动失败保留旧曲、全局与通道预算、抢占与音乐保护、默认优先级、配置快照、池容量、retained preload、持久暂停、`StopAll` 代次取消、事务回滚、外部停止与自然结束、并发上限、音量/静音和主线程构造/调用边界。最终日志为 `artifacts/audio-production-regressions-final-2.log`，编译日志为 `artifacts/audio-core-final-build-2.log`；该结果来自直接执行同一批 NUnit 用例，不是标准 TestRunner 全量结果。主工程 Unity 批量编译因编辑器实例已打开而被阻止，记录为 `artifacts/audio-main-unity-compile-blocked.log`，源码已逐文件核对与隔离验证副本一致；隔离项目配置复验 0 错误、0 警告，日志为 `artifacts/audio-final-project-validation-4.log`。
- 资源内容更新（2026-12-01，隔离 Unity 项目）：66 项资源更新回归用例经直接 Editor 探针全部通过，覆盖清单规范化与身份校验、版本排序、严格语义版本解析、配置与下载上限校验、发布目录生成、激活门控与取消、两段式持久化与启动恢复、回滚、缓存保护、清单深拷贝隔离、HTTPS 重定向降级拒绝和 Android `jar:file:` 路径的纯函数校验，日志为 `artifacts/resource-update-direct-probe-14.log`。Addressables 真实后端探针在 `Use Existing Build` 播放模式下用本地 `file://` 地址和三个实际构建的版本完成检查、准备、激活、缓存清理、离线恢复与回滚，日志为 `artifacts/resource-update-dual-backend-validation-25.log`；`Use Asset Database` 模式拒绝托管更新的探针通过，日志为 `artifacts/resource-update-dual-backend-validation-26-asset-database.log`。该探针还暴露并修复了两个 Addressables provider 并发初始化时共用同一初始化句柄、先完成者释放后另一个报“句柄无效”的问题。以上均为直接探针，不是标准 TestRunner 结果。未验证：YooAsset 的远端准备、激活与缓存清理（需要 Development Player，Editor 中只有纯逻辑用例）、Android 真机、真实 HTTP/HTTPS 服务器与重定向、网络重试与超时、断网与磁盘写满、IL2CPP 玩家；Addressables bundle 未按清单 SHA-256 逐字节校验。

Unity 标准 TestRunner 的未筛选全量运行仍被 `Unity.PerformanceTesting.Editor.TestRunBuilder` 的 `IPrebuildSetup` 阻塞；上述资源筛选测试、音频回归和真实后端探针均未经过标准 TestRunner 全量运行，不能据此宣称全量 EditMode/PlayMode 套件通过。完整日志位于 `artifacts`。

安装器的注册表写入、包安装重试和失败时保持原后端选择已通过无界面探针验证；实际 OpenUPM 下载被环境网络 `ECONNRESET` 阻断，因此 YooAsset 的在线自动安装尚未完成端到端验收，安装窗口也未做人工视觉操作验证。当前环境未安装 IL2CPP 模块，IL2CPP、FairyGUI SDK、真实视觉/交互、真实音频资产与听感、生产联网和目标设备性能仍需继续验证。

可复现命令如下，结果以 `artifacts` 中的 XML、构建报告和日志为准：

```powershell
./scripts/unity-test.ps1 -TestPlatform EditMode
./scripts/unity-test.ps1 -TestPlatform PlayMode
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development -DesktopDevelopmentBackend Il2Cpp
```

该基线不代表商店发布已经验收。macOS、Linux、Android、iOS、WebGL 的构建与发布需要在安装对应模块、SDK 和签名环境的目标机器上继续验证。
