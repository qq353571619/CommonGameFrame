# 性能衡量与预算

框架提供低开销的运行时指标、Profiler 标记、预算检查和 JSON 报告。它用于快速定位趋势，不替代 Unity Profiler、Memory Profiler、Frame Debugger 和真实设备测试。

## 1. 启用

在模块目录中启用 `Frame.Performance`。模块初始化时会创建监控器；在 Editor 或 Development Build 中额外创建屏幕 overlay。

启动后点击右上角 `Performance` 展开，可查看：

- 平滑 FPS、当前帧时间；
- 最近 300 帧的 P50 / P95；
- GC 管理内存、Mono 使用量；
- 主线程托管分配速率；
- Profiler 记录的主线程和渲染线程耗时；
- 显卡名称。

`Capture JSON` 保存当前快照；`Mark Frame` 在 Unity Profiler 帧元数据中写入用户标记，便于回看点击前后的帧。

## 2. 报告位置

Development Build 与 Editor 的默认目录：

```text
<persistentDataPath>/PerformanceReports/
```

Windows 通常位于：

```text
%USERPROFILE%/AppData/LocalLow/<Company>/<Product>/PerformanceReports/
```

报告中包含 Unity 版本、产品版本、设备、系统、GPU、内存、画质、分辨率、帧指标和预算违规项。报告文件名由调用方提供，不要包含用户隐私数据。

## 3. 默认预算

| 指标 | 默认阈值 | 说明 |
|---|---:|---|
| 平滑 FPS | 50 | 通用起点，不是所有平台的目标 |
| P95 帧时间 | 24 ms | 约 41.7 FPS 的帧预算 |
| GC 管理内存 | 512 MB | 长会话需要关注持续增长 |
| 主线程分配速率 | 64 MB/min | 用于发现异常分配趋势 |

这些值只是初始模板。PC 60 FPS 应使用约 `16.67 ms` 帧预算；移动端应根据目标设备、分辨率、发热和稳定帧率制定。不要把编辑器掉帧直接当成真机性能结论。

## 4. 自定义预算

在游戏初始化代码中创建预算并设置：

```csharp
var monitor = CommonKernel.Instance.Resolve<Frame.Performance.IPerformanceMonitor>();
monitor.SetBudget(new PerformanceBudget
{
    MinimumFps = 60f,
    MaximumP95Milliseconds = 16.67f,
    MaximumManagedMegabytes = 384,
    MaximumAllocationMegabytesPerMinute = 24
});
```

只有预算内容变化时才发布 `PerformanceBudgetExceeded`，避免每五秒重复刷屏。项目 CI 可以根据设备类别使用不同预算，不建议全平台共用一个硬阈值。

## 5. 性能采样流程

### 编辑器预检

1. 关闭无关窗口和后台程序。
2. 使用 Development Build，不只用 Editor Play。
3. 执行 10 次菜单到玩法的进入/退出循环。
4. 再执行 10 次暂停、恢复、切场景循环。
5. 查看 `ResourceService.Stats` 的活动句柄是否持续增长。
6. 用 Unity Profiler 的 CPU Usage、GPU Usage 和 Memory 模块采样。

### 真机采样

1. 固定设备型号、系统版本、画质、分辨率和刷新率。
2. 关闭系统省电干扰，记录设备温度和电量状态。
3. 先预热 2–5 分钟，再采样 10–15 分钟。
4. 覆盖启动、菜单、普通战斗、峰值战斗、加载和退出。
5. 每个场景至少重复三次，保留中位数和最差样本。
6. 同时记录 CPU/GPU、内存、网络和崩溃指标。

报告必须能回答“哪台设备、哪个版本、哪个场景、什么画质、持续多久”。没有这些元数据，单个 FPS 数字没有可比性。

## 6. 指标口径

- `Fps` 使用平滑值，适合看趋势，不替代原始帧时间。
- `FrameMilliseconds` 是最近一帧的 `Time.unscaledDeltaTime`。
- `P50 / P95` 基于最近 300 帧采样；预热不足时样本数较少。
- `ManagedBytes` 来自 `GC.GetTotalMemory(false)`。
- `MonoBytes` 来自 Unity Profiler 的 Mono 使用量。
- `AllocationBytesPerMinute` 由 `GC.GetAllocatedBytesForCurrentThread()` 的增量换算，表示 Unity 主线程托管分配速率；不包含其他线程、原生内存或 GPU 资源。
- `MainThreadMilliseconds` / `RenderThreadMilliseconds` 来自 ProfilerRecorder；计数器不可用时为 0。

## 7. 添加业务 Profiler 标记

优先使用 `Unity.Profiling.ProfilerMarker` 的 `Auto` 作用域：

```csharp
using Unity.Profiling;

private static readonly ProfilerMarker CombatTick = new("Game.Combat.Tick");

public void Tick()
{
    using (CombatTick.Auto())
    {
        RunCombat();
    }
}
```

框架在 `Frame.Core.PerformanceMarkers` 提供可复用标记，包含 Kernel、Resources、Scenes、UI、Save、Network、Gameplay 和性能报告采样。标记集中在 Core，业务包无需为了埋点额外依赖可选的 `Frame.Performance`；`Game.Sample` 的玩法 Tick 已使用 `GameplayUpdate`。标记应覆盖可测量的工作块，不要给每个对象、每颗子弹、每个 UI 像素创建独立标记。

Profiler Marker 不会主动把数据写到 JSON。运行时报告是轻量指标；深入归因仍需在 Unity Profiler 中采集。

## 8. 常见问题定位

| 现象 | 优先检查 |
|---|---|
| P95 高但平均 FPS 尚可 | GC、资源同步加载、场景激活峰值、UI 重建 |
| Alloc MB/min 持续升高 | 每帧 LINQ、装箱、闭包、集合扩容、字符串拼接 |
| 管理内存持续上涨不回落 | 未释放资源句柄、事件未退订、静态集合、缓存无上限 |
| 主线程正常但实际卡顿 | 渲染线程、GPU 等待、VSync、后台 I/O |
| 加载后首次进入玩法卡顿 | Shader 变体、资源预热、所选资源后端的 bundle 依赖 |
| UI 操作时掉帧 | Canvas 重建、图集、TextMeshPro 字形、过度透明和模态全屏 |
| 音频增多后变慢 | 声源数量、同时播放数、压缩格式、3D 音源更新 |
| 仅 Editor 卡顿 | Domain Reload、Inspector、Gizmos、资源导入、Editor 采集开销 |

## 9. 工具能力边界

当前自动报告不直接包含：

- Draw Call、SetPass Call、overdraw；
- GPU 指令级时间；
- 纹理、Mesh、Audio、AnimationClip 的分类内存；
- 每帧 GC.Alloc 精确字节数；
- 业务函数调用栈和自动根因分析。

这些内容使用以下工具：

- Unity Profiler：CPU/GPU、Markers、调用栈、帧对比；
- Memory Profiler：Native/Managed 内存快照、对象保留路径；
- Frame Debugger：Draw Call 和渲染顺序；
- Unity Build Report / Addressables Analyze / YooAsset Build Report：包体、重复资源和依赖；
- Platform Profiler：Xcode Instruments、Android GPU Inspector、RenderDoc 等。

## 10. 发布门禁建议

在目标设备上执行，不以 Editor 结果替代：

- 连续 15 分钟 P95 不超过目标帧预算；
- 普通场景和峰值场景分别满足 CPU/GPU 预算；
- 30 次场景往返后活动资源句柄回到基线；
- 30 次背包/UI 开关后 Mono 内存无单向增长；
- 无未处理异常、崩溃、ANR 和持续网络错误；
- 首包、热更新包和峰值内存满足平台限制；
- 存档迁移和离线启动通过。

性能未达标时先保留测量证据，再优化占用最大的模块。不要同时修改渲染、资源、GC 和网络后只比较一次 FPS。
