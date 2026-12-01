# 架构与边界

## 1. 分层

```text
┌─────────────────────────────────────────────┐
│ Game / Feature Packages                     │
│ 玩法、关卡、任务、战斗、叙事、平台 SDK         │
├─────────────────────────────────────────────┤
│ Infrastructure Packages                     │
│ Resources Scenes UI Audio Input Data Net ... │
├─────────────────────────────────────────────┤
│ Frame.Core                                  │
│ Kernel Modules Services Events Ticks Utils   │
└─────────────────────────────────────────────┘
```

依赖只能向下。基础设施包可以依赖 Core 和更下层的基础设施包，不能反向依赖某个游戏。渲染管线、联网协议、存档加密、云服务、广告、支付、账号和平台 SDK 都通过适配器接入。

## 2. 启动流程

1. `Bootstrap.unity` 中的 `CommonBootstrap` 被唤醒并跨场景保留。
2. `CommonKernel.BootstrapAsync` 注册事件总线、统一 Tick 和游戏时钟。
3. `ModuleGraph` 检查重复 ID、缺失依赖和循环依赖，按拓扑顺序实例化模块。
4. 所有模块先执行 `ConfigureServices`，再按顺序执行 `InitializeAsync`。
5. 初始化成功后创建 `KernelDriver`，每帧依次派发 PreUpdate、Update、LateUpdate、Unscaled。
6. 业务层通过 `ISceneService` 进入菜单或玩法场景。
7. 退出时逆序关闭模块；模块在 `ShutdownAsync` 中等待资源、场景、UI 和音频清理完成，然后释放服务与仍持有的句柄。

`Shutdown()` 只发起关停并立即返回；需要确认清理完成时等待 `ShutdownAsync()` 或 `KernelState.Stopped`，不要假设调用 `Shutdown()` 后服务已经释放。

模块声明顺序只用于同层排序，不能越过依赖关系。例如 Scenes 依赖 Resources，即使 Scenes 的 `InitializeOrder` 更小，Resources 仍先初始化。

## 3. 服务容器

- `RegisterInstance<T>`：容器拥有实例，退出时若实现 `IDisposable` 会调用 `Dispose`；容器不会自动等待 `IAsyncDisposable`。
- `RegisterFactory<T>(Func<T>)`：延迟创建并缓存单例。
- `RegisterFactory<T>(Func<IServiceResolver, T>)`：用于构造时解析依赖。
- `Resolve<T>` / `TryResolve<T>`：业务层只依赖接口，不直接 new 默认实现。
- 重复注册会报错，避免“最后一个覆盖前一个”的隐性 bug。

不要每个 UI 按钮或每颗子弹都访问服务容器。模块在初始化/进入场景时解析一次，字段缓存接口引用。

## 4. 事件与线程

- 事件使用 `readonly struct`，避免事件对象长期驻留。
- `EventBus.Publish` 在调用者线程同步执行处理器，处理器异常会被记录但不会中断其他订阅者。
- Unity API 只能在主线程调用。
- 网络/文件等后台任务完成后，使用 `MainThread.Post` 或 `MainThread.RunAsync` 回到主线程。
- 不要从一个订阅者中直接修改订阅列表；订阅和退订本身是线程安全的。
- 跨线程高频数据应进入无锁队列，在 `Tick` 中批量消费，不要每包都发布 Unity 事件。

## 5. 资源所有权

资源服务通过 `IResourceProvider` 使用所选后端，业务代码不直接依赖 Addressables 或 YooAsset：

- `ResourceProviderConfig` 选择后端；适配程序集通过 `versionDefines` 和 `defineConstraints` 仅在对应 UPM 包可用时编译，运行时通过带 `ResourceProviderFactoryAttribute` 的工厂创建提供器。
- `LoadAssetAsync<T>` 返回 `IAssetHandle<T>`，使用结束必须 `Dispose`。
- `InstantiateAsync` 返回 `IObjectHandle<GameObject>`，销毁实例必须释放句柄。
- `LoadSceneAsync` 返回 `ISceneHandle`，场景模块负责跟踪和卸载。
- Addressables 与 YooAsset 适配器都负责取消或失败路径上的句柄清理；取消等待不会强行终止后端已经启动的全部工作。YooAsset 场景取消后会保留句柄直到迟到加载结束并完成卸载，适配器销毁包裹前也会等待这些清理任务收尾。YooAsset 的包获取/释放、共享初始化与销毁按包串行管理；单个调用方取消只退出等待，不会取消同包其他调用方共享的官方初始化。
- `ResourceService.PreloadAsync` 用于预热，加载后立即释放句柄，不等于把资源永久留在内存。
- `ConfigService` 通过同一资源接口预加载目录中的 JSON TextAsset，并立即释放句柄；全部表导入成功后才原子替换快照，取消或重载失败保留旧快照。
- `AudioService.PreloadAsync` 在服务生命周期内保留带引用计数的资源根句柄，供后续播放复用；最后一个子租约释放或服务关停时释放根句柄。不要将两者当作相同的缓存策略。
- `ResourceService.Stats` 用于发现未释放句柄；后端 bundle、缓存和原生内存仍应结合 Memory Profiler 检查。
- Resources、Scenes、UI、Audio 服务实现 `IAsyncDisposable`。`Dispose()` 会发起同一套清理，空闲时可能同步完成；有挂起操作时不会阻塞等待。关停、测试和编辑器流程需要确定完成时使用 `await DisposeAsync()`，模块应在 `ShutdownAsync` 中完成等待后再返回。

资源内容更新由 `ResourceUpdateService` 统一编排，业务只依赖 `IResourceUpdateService`；`ResourceProviderConfig.Backend` 决定调用 Addressables 或 YooAsset 的 `IResourceUpdateProvider`。版本顺序固定为 `Revision -> BuildNumber -> 数字语义版本`，同一 `Version/BuildNumber/Revision` 不允许对应不同内容。流程为“检查远端清单 -> 准备并校验缓存 -> 等待在途资源加载结束 -> 原子保存带 `PendingActivation` 标记的 Active/Previous 意图 -> 激活后端 -> 清除标记”，激活失败会尝试恢复旧后端和旧状态；启动时发现未清除的标记会恢复 Previous 而不是重试目标版本。持久化状态位于 `Application.persistentDataPath/CommonFrame/ResourceUpdates/<Backend>/<PackageName>/state.json`。

Addressables 适配器保留并校验原始 catalog 的 SHA-256，准备阶段不把候选 locator 注册到全局查找表，激活时才替换旧 content locator；bundle URL 按 `BundleName + Hash128` 路由到对应的不可变 `ContentPath`。YooAsset 适配器校验 manifest、package 和 bundle 的完整身份；YooAsset `3.0.7` 的公开清理 API 无法安全保留任意 Active/Previous/Available/Initial 集合并淘汰其他 bundle，因此当前 `ClearCacheAsync` 只精确删除 `ManifestFiles` 下已知且未受保护的 manifest/hash，bundle 数据与未知文件均保留。缓存清理始终保护 Active、Previous、刚下载完成的 Available 和内置 Initial 版本。YooAsset 托管更新在 WebGL 上明确不支持，在 Editor 中只允许使用模拟加载，准备与清理必须使用 Development Player。Addressables 托管更新在 Editor 中要求 `Use Existing Build` 播放模式，`Use Asset Database` 模式会被明确拒绝。资源内容更新不包含 C#/DLL、HybridCLR 代码包或原生插件更新，也不替代现有 `Frame.Editor.HotUpdate` 代码发布流程。

## 6. 程序集边界

- `Game.Client` 是示例入口，只引用示例实际使用的框架包；极简空白工程可以只引用 `Frame.Core`。删除基础设施 package 时，应同步检查示例 asmdef、模块目录和序列化资源。
- 每个游戏功能创建独立 `.asmdef`，只引用它实际使用的 package。
- package 之间不得形成程序集循环依赖。
- Editor 代码放入 `Editor/` 或独立 Editor asmdef，不能进入运行时程序集。
- 第三方 SDK 放在 adapter package，通过接口注入，不污染 Core。

## 7. 典型组合

| 项目 | 建议保留 |
|---|---|
| 极简单机 | Core、Data、Scenes、Resources、Performance |
| 2D 手游 | 上述 + UI、Audio、Input、Localization、Rendering |
| 3D 动作游戏 | 上述 + Gameplay，另建 Animation/Physics/Combat package |
| 回合制/卡牌 | Core、Data、UI、Audio、Localization、Gameplay |
| 联机游戏 | Core、Net、Data、UI、Input，另建应用协议、会话恢复和状态同步 package |
| WebGL 小游戏 | Core、Resources、UI、Audio、Input、Localization、Performance |
| 叙事/视觉小说 | Core、Data、UI、Audio、Localization，另建 Narrative package |

保留不等于全部启用。运行时是否启动由 `ModuleCatalog` 决定；编译期是否可删除由 package 和 asmdef 依赖决定。

## 8. 明确不在 Core 内的内容

- 具体玩法循环和战斗公式。
- ECS、物理引擎、动画状态机或寻路实现。
- 生产服务器、房间匹配、反作弊和账号系统。
- TLS、令牌刷新和加密协议实现。
- 支付、广告、排行榜、云存档和平台合规。
- 渲染管线 shader、后处理、光照和具体素材规范。

这些内容应由对应 package 提供稳定的适配接口，避免未来更换技术时重写整个项目。
