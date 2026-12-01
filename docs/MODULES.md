# 模块制作与热插拔

框架的“热插拔”指编译期可裁剪的 UPM package，以及运行期由 `ModuleCatalog` 选择启用的模块。它不是 Unity 运行时动态下载程序集，也不保证把任意两个模块随意拼接就能得到一款游戏。

## 1. 三层组合方式

| 层级 | 控制什么 | 修改位置 |
|---|---|---|
| Package / asmdef | 代码是否参与编译、能引用哪些 API | `manifest.json`、`.asmdef` |
| ModuleCatalog | 当前产品启动哪些模块 | `ModuleCatalog.asset` |
| 游戏功能代码 | 某个场景、玩法或平台如何使用服务 | `Assets/_Project` 或独立功能 package |

例如，一个单机回合制项目可以删除 Net、TCP 和联机协议；一个 WebGL 项目可以删除本地 TCP  Transport，保留 Core、Resources、UI 和 Data。不要只把模块从目录中取消，却让游戏程序集继续引用已删除包的命名空间。

## 2. 安装已有 package

当前仓库使用 embedded package。直接复制 `GameClient/Packages/com.common.frame.<name>` 即可。

其他工程可以在 `Packages/manifest.json` 使用本地路径：

```json
{
  "dependencies": {
    "com.common.frame.core": "file:../CommonGameFrame/GameClient/Packages/com.common.frame.core",
    "com.common.frame.resources": "file:../CommonGameFrame/GameClient/Packages/com.common.frame.resources"
  }
}
```

如果推到 Git 仓库或 UPM registry，则替换为对应 Git URL 或 registry 版本。不要在多个工程中复制后各自修改同一份 Core；公共修复应回到上游 package。

## 3. 创建一个功能 package

以任务系统为例：

```text
GameClient/Packages/com.game.features.quests/
├─ package.json
├─ Runtime/
│  ├─ Game.Quests.asmdef
│  ├─ IQuestService.cs
│  ├─ QuestService.cs
│  ├─ QuestModels.cs
│  └─ QuestModule.cs
└─ Tests~/
   └─ Editor/
      ├─ Game.Quests.Tests.asmdef
      └─ QuestServiceTests.cs
```

`package.json`：

```json
{
  "name": "com.game.features.quests",
  "version": "1.0.0",
  "displayName": "Game Quests",
  "description": "Quest definitions, progress and rewards.",
  "unity": "6000.0",
  "dependencies": {
    "com.common.frame.core": "1.0.0"
  }
}
```

`Game.Quests.asmdef`：

```json
{
  "name": "Game.Quests",
  "rootNamespace": "Game.Quests",
  "references": ["Frame.Core"],
  "autoReferenced": true,
  "defineConstraints": []
}
```

如果任务系统需要存档接口，再增加 `Frame.Data`；需要 UI 时才增加 `Frame.UI`。不要为了“以后可能用到”把全部基础设施加入引用。

## 4. 实现服务

先定义稳定接口，业务层只依赖接口：

```csharp
public interface IQuestService
{
    IReadOnlyList<QuestState> Quests { get; }
    void Accept(string questId);
    void ReportProgress(string questId, int amount);
}
```

实现类通过构造函数接收依赖，由服务容器创建：

```csharp
public sealed class QuestService : IQuestService
{
    private readonly IEventBus _events;
    private readonly Dictionary<string, QuestState> _quests = new(StringComparer.Ordinal);

    public QuestService(IEventBus events) => _events = events;

    public IReadOnlyList<QuestState> Quests => _quests.Values.ToArray();

    public void Accept(string questId)
    {
        if (string.IsNullOrWhiteSpace(questId))
            throw new ArgumentException("Quest id is required.", nameof(questId));
        if (!_quests.TryAdd(questId, new QuestState(questId)))
            throw new InvalidOperationException($"Quest '{questId}' is already active.");
    }

    public void ReportProgress(string questId, int amount)
    {
        if (amount < 0)
            throw new ArgumentOutOfRangeException(nameof(amount));
        if (!_quests.TryGetValue(questId, out var state))
            return;

        state.Progress += amount;
        _events.Publish(new QuestProgressChanged(questId, state.Progress));
    }
}
```

事件使用 `readonly struct`。不要把 Unity 对象、业务实体类或大型对象图作为事件长期传递。

## 5. 实现启动模块

如果服务需要初始化、加载配置或每帧更新，创建 `ModuleBase` 子类：

```csharp
[UnityEngine.Scripting.Preserve]
public sealed class QuestModule : ModuleBase
{
    public override string Id => "Game.Quests";
    public override IReadOnlyList<string> Dependencies => Array.Empty<string>();
    public override int InitializeOrder => 800;

    public override void ConfigureServices(IServiceRegistry services)
    {
        services.RegisterFactory<IQuestService>(resolver =>
            new QuestService(resolver.Resolve<IEventBus>()));
    }

    public override Task InitializeAsync(
        IServiceResolver services,
        CancellationToken cancellationToken)
    {
        services.Resolve<IQuestService>();
        return Task.CompletedTask;
    }

    public override Task ShutdownAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}
```

要求：

- `Id` 全工程唯一，推荐 `公司.产品.功能`；
- `Dependencies` 使用其他模块的 `Id`，不是程序集名；
- `InitializeOrder` 只影响无依赖关系模块的相对顺序；
- `ConfigureServices` 必须幂等且不能执行异步 I/O；
- 初始化失败必须抛出异常，由内核执行回滚；
- 后台任务必须接收取消令牌；
- 长生命周期资源在 `ShutdownAsync` 中释放；服务实现 `IAsyncDisposable` 时必须等待 `DisposeAsync()`，不能只调用 `Dispose()` 就假定异步清理已完成；
- 模块通过目录中的类型名反射实例化，必须添加 `[UnityEngine.Scripting.Preserve]`，避免 IL2CPP 裁剪。

## 6. 注册与替换模块

`Common Frame > Module Catalog` 会通过 `TypeCache` 扫描所有具体 `IModule` 类型。保存后，目录记录类型名、程序集名、顺序和依赖。

替换默认实现时采用接口 + adapter：

1. 取消目录中的 `Frame.Net`；
2. 新建 `Game.Net.Production` package；
3. 引用 `Frame.Net` 的接口程序集，或把稳定接口提取到更底层的 Contracts package；
4. 注册自己的 `INetworkTransport` / 会话实现；
5. 用自己的模块替代默认模块。

服务容器不允许重复注册同一个接口。因此不能在不取消默认模块的情况下直接覆盖网络服务。

## 7. 删除或裁剪模块

以删除音频为例：

1. 从 `ModuleCatalog` 取消 `Frame.Audio`。
2. 搜索所有 `.asmdef` 中的 `Frame.Audio` 和源码中的 `Frame.Audio` / `IAudioService`。
3. 删除直接依赖音频的功能，或把它拆成可选 adapter。
4. 从 `Packages/manifest.json` 移除不需要的第三方依赖。
5. 删除 `GameClient/Packages/com.common.frame.audio`。
6. 重新打开工程，等待编译完成。
7. 运行 `Common Frame > Validate Project` 和 EditMode 测试。
8. 构建并实际启动，确认没有资源地址或场景引用残留。

不要只删除目录里的包；已注册到资源后端的音频资源、场景上的组件和序列化引用可能继续指向旧程序集。

## 8. 程序集依赖规则

推荐依赖方向：

```text
Game.Feature
    ↓
Infrastructure（UI / Scenes / Audio / Net ...）
    ↓
Frame.Core
```

禁止：

- Core 引用任何基础设施或游戏包；
- 基础设施包引用某个游戏；
- A 引用 B、B 又引用 A；
- Editor 工具被运行时程序集引用；
- 为调用一个方法引入整个不必要平台 SDK。

跨包公开类型应保持少量、稳定。内部实现使用 `internal`，不要把所有辅助类都变成 public API。

## 9. 测试模块

EditMode 测试覆盖：

- 服务初始状态和边界条件；
- 事件是否发布、退订后是否停止；
- 模块依赖图；
- 数据迁移；
- 取消操作不会留下半完成状态；
- `ShutdownAsync` 后句柄、计时器和后台任务均释放。

PlayMode 测试覆盖：

- 与所选资源后端的真实加载和释放；
- 场景切换；
- UI 输入与弹栈；
- 暂停、失焦和恢复；
- 退出时清理。

测试程序集使用 `UNITY_INCLUDE_TESTS` 约束，避免测试代码进入正式构建。

## 9. 配置表模块

`Frame.Config` 依赖 Resources，在默认目录中的初始化顺序为 45。`Common Frame > Config Catalog` 创建并校验 `Assets/_Project/Resources/ConfigCatalog.asset`；每个启用条目填写逻辑表名、一个或多个 JSON 资源路径、生成表类型、导入器 ID。

内置 `Luban` 导入器支持 Luban 的 `cs-simple-json + json` 生成结果：

- 单表类型可配置一个 JSON，支持 `LoadFromJson(string)` 或 `TbItem(JSONNode)` 构造函数；
- 聚合类型配置 `cfg.Tables` 时，将该条目所需的全部 JSON 加入 `JsonPaths`。预加载完成后，`Tables(Func<string, JSONNode>)` 的 loader 按逻辑文件名匹配文件并执行生成的引用解析；
- 其他 Luban 输出格式使用自定义导入器，不强制引入 SimpleJSON 或 Newtonsoft。

自定义导入器实现 `IConfigTableImporter`。既可在目录中填写 `ImporterTypeName` / `ImporterAssemblyName` 和匹配的 `ImporterId`，由服务缓存创建，也可在首次 `LoadAsync` 前调用 `ConfigService.RegisterImporter`。类型和构造函数都通过反射访问，因此自定义导入器及仅被目录引用的生成表根类型必须添加 `[UnityEngine.Scripting.Preserve]`。聚合 `Tables` 模式还会反射实例化 JSON loader 泛型委托，发布前必须用目标 IL2CPP 构建验证，必要时通过 `link.xml` 保留对应泛型实例；不能把 Editor/Mono 通过当作裁剪安全证明。

业务通过 `IConfigService.GetTable<T>()`、`TryGetTable<T>()` 或 `GetTable(name)` 读取当前快照。`LoadAsync` 可重复调用执行重载；加载、解析或导入失败不会发布部分表，旧快照继续可用。

## 10. 版本与发布

package 使用语义化版本：

- Patch：兼容修复；
- Minor：向后兼容的新功能；
- Major：删除 API、改变序列化格式或依赖版本。

存档 schema 与客户端版本是两件事。存档变化通过 `RegisterMigration` 升级；不要依赖客户端版本号自动推导存档结构。发布新 package 前运行引用它的最小工程和目标平台构建，避免“框架工程能编译，产品工程不能编译”。
