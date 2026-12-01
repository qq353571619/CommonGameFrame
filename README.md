# CommonGameFrame

面向 Unity 6 的模块化通用客户端框架。它以 UPM package 为边界，将启动内核、资源、场景、UI、音频、输入、配置表、存档、网络、本地化、玩法、渲染和性能工具拆开，通过模块目录组合，而不是通过一个巨大的单例工程堆叠功能。

## 适用范围

- 2D / 3D、单机 / 联机、PC / 主机 / 移动端 / WebGL 客户端。
- 核心层不依赖 URP、UGUI、Addressables、YooAsset、Input System 或某个游戏类型。
- 默认示例使用 Unity 6000.6.8f1、URP 17.6、Input System 1.20、Addressables 5.0；可在 `Common Frame > Resources` 切换为 YooAsset。
- 网络层提供 TCP、UDP、WebSocket、离线 Loopback、可替换消息 codec、内置消息头、Protobuf body 适配、心跳和基础自动重连；生产联机仍需实现认证、加密、会话恢复、预测回滚和服务器方案。
- 框架提供通用基建，不假装自动覆盖所有玩法。战斗、技能、任务、叙事、开放世界、ECS、物理和平台 SDK 应按项目创建独立 package。

## 五分钟启动

1. 使用 Unity `6000.6.8f1` 打开 [GameClient](GameClient)。
2. 等待 Package Manager 完成测试框架解析。
3. 打开 `Common Frame > Resources`，选择 Addressables 或 YooAsset；窗口会安装所需包，编译后自动准备对应编辑器配置。
4. 选择 `Common Frame > Generate Bootstrap Scene`。
5. 选择 `Common Frame > Module Catalog`，确认模块后点击 `Save Catalog`。
6. 将 `Assets/_Project/Scenes/Bootstrap.unity` 加入 Play，内核会按依赖顺序启动所有模块。

默认启动场景会运行 `Game.Sample`：展示金币界面，并提供赚取、保存、读取和中英文切换。正式游戏可在入口模块进入 `MainMenu` 或 `Gameplay` 后，再通过 `ISceneService` 加载所选后端的资源场景。

## 本地验证

```powershell
# EditMode 测试
./scripts/unity-test.ps1 -TestPlatform EditMode

# Windows 开发构建
./scripts/unity-build.ps1 -Target StandaloneWindows64 -Development

# Android Release（签名信息通过环境变量提供）
./scripts/unity-build.ps1 -Target Android
```

未找到编辑器时，通过 `-UnityPath "D:\Program Files\Unity 6000.6.8f1\Editor\Unity.exe"` 指定，或设置 `UNITY_EDITOR_PATH`。

## Package 地图

| Package | 职责 | 主要依赖 |
|---|---|---|
| `com.common.frame.core` | 内核、模块图、服务容器、事件、Tick、状态机、对象池 | 无框架包 |
| `com.common.frame.resources` | 后端无关的资源、实例、场景句柄及生命周期 | Core；可选 Addressables/YooAsset 适配器 |
| `com.common.frame.scenes` | 异步切场、加载、卸载 | Core、Resources |
| `com.common.frame.ui` | 后端无关的面板/组件生命周期、缓存、面板栈、模态及独立 Widget；可选 UGUI/FGUI 适配 | Core、Resources |
| `com.common.frame.audio` | 音频通道、3D/2D 播放、声源池 | Core、Resources |
| `com.common.frame.input` | Action Map、设备识别、玩法/UI 输入切换 | Core、Input System |
| `com.common.frame.config` | ScriptableObject 配置表目录、原子快照、自定义导入器、Luban JSON 适配 | Core、Resources |
| `com.common.frame.data` | 原子存档、SHA-256、迁移、加密适配器 | Core |
| `com.common.frame.net` | TCP/UDP/WebSocket 会话、自定义 codec、内置消息头、Protobuf body、Loopback、心跳与重连 | Core |
| `com.common.frame.localization` | 多语言、回退、格式化 | Core |
| `com.common.frame.gameplay` | 流程、经济、背包 | Core |
| `com.common.frame.rendering` | 相机生命周期、画质预设、分辨率与帧率 | Core |
| `com.common.frame.performance` | 帧指标、Profiler、预算、报告 | Core、Profiling Core |
| `com.common.frame.editor` | 目录工具、校验、构建、测试入口 | Core、Resources、Test Framework |
| `com.common.frame.tests` | EditMode/PlayMode 回归测试 | 各运行时包、Editor、Test Framework |

所有 package 都位于 [GameClient/Packages](GameClient/Packages)，可以复制到其他工程或改为 Git/UPM 源。项目示例测试位于 `Assets/_Project/Tests/Editor` 的 `Game.Client.Tests` 程序集中；包治理会拒绝 package 程序集反向引用项目程序集。

## 文档

- [架构与边界](docs/ARCHITECTURE.md)
- [从零开发指南](docs/DEVELOPMENT.md)
- [模块制作与热插拔](docs/MODULES.md)
- [性能衡量与预算](docs/PERFORMANCE.md)
- [构建、发布与回滚](docs/RELEASE.md)

## 目录约定

```text
CommonGameFrame/
├─ GameClient/                 # Unity 工程
│  ├─ Assets/_Project/        # 项目代码、配置、启动场景、游戏内容
│  └─ Packages/               # 嵌入式 UPM packages
├─ docs/                      # 工程与发布文档
├─ scripts/                   # Unity 批处理入口
└─ .github/workflows/         # CI 示例
```

不要提交 `Library`、`Temp`、`Logs`、`Builds`、密钥、`.env` 或平台证书。发布产物与性能报告默认也不会进入版本库。
