#nullable enable

using System;
using System.IO;
using Frame.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Frame.Editor
{
    /// <summary>
    /// 启动场景生成器。负责产出「唯一入口场景」，并把它的路径写进 Build Settings 的首位。
    /// </summary>
    /// <remarks>
    /// 为什么必须由工具生成而不是手搭：框架约定整个 Player 只加载一个 <c>Bootstrap.unity</c>，
    /// 其余内容（UI、模块、热更代码）全部在运行期动态装配。手搭场景极易漏挂组件、
    /// 或者忘记把场景加到 Build Settings，构建出来就是一个黑屏包。
    /// 因此这里把「建场景 + 挂 CommonBootstrap + 写入构建列表」三件事绑成一个原子操作。
    /// <para>
    /// 该类只存在于 Editor 程序集，运行期不可见。它写出的场景资产一旦生成即为纯数据，
    /// 不会在 Player 里回调任何 Editor 代码。
    /// </para>
    /// </remarks>
    public static class BootstrapSceneGenerator
    {
        /// <summary>启动场景所在的目录（相对 Unity 工程根）。固定路径便于构建脚本与校验器直接定位。</summary>
        public const string SceneDirectory = "Assets/_Project/Scenes";

        /// <summary>启动场景的完整资产路径。全工程唯一的入口场景，不要改名。</summary>
        public const string ScenePath = SceneDirectory + "/Bootstrap.unity";

        /// <summary>菜单入口。以「交互模式」生成，会先询问是否保存当前已修改的场景。</summary>
        [MenuItem("Common Frame/Generate Bootstrap Scene", priority = 21)]
        public static void GenerateFromMenu() => Generate(interactive: true);

        /// <summary>
        /// 生成（或重新生成）启动场景，覆盖已有文件。
        /// </summary>
        /// <param name="interactive">
        /// 是否为人工触发。为 <c>true</c> 时先弹「保存当前场景」对话框；
        /// 构建流水线调用时传 <c>false</c>，避免批处理模式下弹窗卡死进程。
        /// </param>
        /// <remarks>
        /// 该方法会<b>切换当前打开的场景</b>（<see cref="NewSceneMode.Single"/>），
        /// 因此绝不能在用户正在编辑关卡时被自动调用——这也是区分 interactive 的根本原因。
        /// </remarks>
        public static void Generate(bool interactive)
        {
            // 交互触发时必须先处理未保存的场景修改：紧接着就要 NewScene(Single)，
            // 未保存的内容会被直接丢弃。用户在对话框点「取消」则整个生成流程放弃。
            if (interactive && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            // 目录可能不存在（首次拉取工程），CreateDirectory 对已存在目录是幂等的。
            Directory.CreateDirectory(SceneDirectory);

            // 先确保模块目录资产存在：CommonBootstrap 依赖它来解析要启动哪些模块。
            // 若在挂组件之后再创建，SetCatalog 拿到的会是 null，场景会是坏的。
            var catalog = ModuleCatalogFactory.EnsureCatalog();

            // 用空场景覆盖当前场景：入口场景不需要相机与灯光，一切由运行期装配。
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 挂载唯一的常驻引导对象。它标记了 DontDestroyOnLoad，跨场景存活。
            var bootstrapObject = new GameObject("CommonBootstrap");
            var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();

            // 把模块目录写进序列化字段。注意这是资产引用，构建时会一起打进包体。
            bootstrap.SetCatalog(catalog);

            // 热更配置来自独立 Profile 资产：生成场景时把当前配置「快照」进场景，
            // 保证同一份场景在任何机器上构建出的行为一致。
            var hotUpdateProfile = HotUpdate.HotUpdateProfileFactory.Load();
            bootstrap.ConfigureHotUpdate(
                hotUpdateProfile.Enabled,
                hotUpdateProfile.CodePackageName,
                hotUpdateProfile.FailurePolicy,
                activateBundledPackage: true);

            // 保存到固定路径并覆盖旧文件。此时场景内所有对象都已配置完毕。
            EditorSceneManager.SaveScene(scene, ScenePath);

            // 直接把 Build Settings 的启用场景列表替换为「只有启动场景」。
            // 这是刻意的：任何被误加进来的其他场景都会破坏「单入口」约定。
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, enabled: true) };

            // 落盘资产数据库，否则新建的场景文件可能只存在于内存中。
            AssetDatabase.SaveAssets();
            Debug.Log($"Bootstrap scene ready: {ScenePath}");
        }

        /// <summary>
        /// 确保启动场景存在且已按当前 Profile 刷新过热更配置；不改变场景结构。
        /// </summary>
        /// <remarks>
        /// 构建前调用。<see cref="Generate(bool)"/> 会重搭整个场景，是破坏性的；
        /// 而这里只做「补建 + 就地更新配置」，保留用户在场景里手工添加的调试对象。
        /// 区别很重要：构建流程不应无故抹掉开发者临时放在入口场景里的东西。
        /// </remarks>
        public static void EnsureScene()
        {
            // 场景缺失（新克隆的工程）时退化为完整生成，此时不弹窗。
            if (!File.Exists(ScenePath))
            {
                Generate(interactive: false);
                return;
            }

            // 以独占模式打开场景：后面的序列化改动必须作用在真正被编辑的这个场景实例上。
            var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);

            // 用类型查找而不是按名字找，避免有人改了对象名就失效。
            // 找不到说明场景被破坏（组件丢失），直接报错而不是静默补一个——
            // 静默补建会掩盖资产损坏问题，导致线上行为诡异。
            var bootstrap = UnityEngine.Object.FindAnyObjectByType<CommonBootstrap>();
            if (bootstrap == null)
                throw new InvalidOperationException($"Bootstrap scene '{ScenePath}' does not contain CommonBootstrap.");

            // 与 Generate 保持一致：每次构建都把当前 Profile 重新写入场景，
            // 这样「改了 Profile 但忘了重新生成场景」不会导致配置与实际不符。
            var hotUpdateProfile = HotUpdate.HotUpdateProfileFactory.Load();
            bootstrap.ConfigureHotUpdate(
                hotUpdateProfile.Enabled,
                hotUpdateProfile.CodePackageName,
                hotUpdateProfile.FailurePolicy,
                activateBundledPackage: true);

            // 必须显式标脏再保存：通过代码改序列化字段不会自动置脏，
            // 漏掉这一步会导致 SaveScene 写回的是修改前的旧数据。
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();

            // 重新写一遍构建列表，防止被其他工具或人工改动打乱。
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, enabled: true) };
        }
    }
}
