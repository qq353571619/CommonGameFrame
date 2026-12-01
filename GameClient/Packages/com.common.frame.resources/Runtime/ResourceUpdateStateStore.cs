#nullable enable

using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    /// <summary>
    /// 资源热更的本地状态：当前生效版本、上一个可用版本、以及「已准备待激活」的版本。
    /// </summary>
    /// <remarks>
    /// 三个槽位对应热更的三个阶段，缺一不可：
    /// <see cref="Active"/> 是正在用的；<see cref="Previous"/> 提供回滚兜底；
    /// <see cref="PendingActivation"/> 用于「下载完成但还没切换」的断点续传场景——
    /// 有了它，玩家在下载完成后杀掉进程，下次启动不必重下。
    /// 字段是公开可变字段而非属性，因为 <see cref="JsonUtility"/> 不支持属性序列化。
    /// </remarks>
    [Serializable]
    public sealed class ResourceUpdateState
    {
        /// <summary>状态文件格式版本，与清单版本共用同一个常量。不匹配时整个状态文件被视为损坏。</summary>
        public int SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion;
        /// <summary>当前生效的版本。为 null 表示尚未做过任何热更，使用随包资源。</summary>
        public ResourceVersionManifest? Active;
        /// <summary>上一个可用版本。激活新版本前会写入，用于激活失败后的回滚。</summary>
        public ResourceVersionManifest? Previous;
        /// <summary>已准备完成但尚未激活的版本。非 null 时启动可直接尝试激活，跳过下载。</summary>
        public ResourceVersionManifest? PendingActivation;
    }

    /// <summary>
    /// 状态文件的读写器。所有热更状态都落在 <c>persistentDataPath/CommonFrame/ResourceUpdates</c> 下，
    /// 按「后端 / 包名」两级目录隔离。
    /// </summary>
    /// <remarks>
    /// 按后端分目录而不是共用一个 state.json，是因为同一台设备可能因为 AB 测试同时存在多套资源，
    /// 混在一起会让激活指针相互覆盖。
    /// 该类本身不做并发控制：调用方（<see cref="ResourceUpdateService"/>）已经用信号量串行化了所有写入。
    /// </remarks>
    public sealed class ResourceUpdateStateStore
    {
        /// <summary>状态文件绝对路径。构造时确定，之后不再变化，因此可以安全共享。</summary>
        private readonly string _statePath;

        /// <summary>构造存储并确定路径。</summary>
        /// <param name="backend">资源后端，作为路径的一级目录。</param>
        /// <param name="packageName">资源包名，作为路径的二级目录。</param>
        /// <exception cref="ArgumentException">包名非法（为空、过长、含路径分隔符或 <c>..</c>）时抛出。</exception>
        /// <remarks>
        /// 包名必须校验：它会直接拼进文件路径，不校验就等于允许外部输入做路径穿越，
        /// 可能把状态写到 persistentDataPath 之外。
        /// </remarks>
        public ResourceUpdateStateStore(ResourceBackend backend, string packageName)
        {
            ValidatePackageName(packageName);
            _statePath = Path.Combine(
                Application.persistentDataPath,
                "CommonFrame",
                "ResourceUpdates",
                backend.ToString(),
                packageName,
                "state.json");
        }

        /// <summary>状态文件路径，供日志与诊断面板展示。</summary>
        public string StatePath => _statePath;

        /// <summary>
        /// 读取状态。文件不存在时返回空状态而不是抛异常——首次启动就是这种情况。
        /// </summary>
        /// <returns>状态对象；无文件时为全空的新实例。</returns>
        /// <exception cref="InvalidDataException">文件过大、JSON 无法解析、版本不匹配或内嵌清单非法时抛出。</exception>
        /// <remarks>
        /// 这里选择「抛异常」而不是「返回空状态」：状态文件损坏意味着玩家可能已经下载了一堆资源却无法确认
        /// 哪些能安全删除，静默重置会造成磁盘泄漏，交上层按策略处理更合适。
        /// </remarks>
        public ResourceUpdateState Load()
        {
            if (!File.Exists(_statePath))
                return new ResourceUpdateState();
            var info = new FileInfo(_statePath);
            // 状态文件包含三份内嵌清单，正常只有几十 KB。65 MiB 的上限是为了挡住被写坏的超大文件。
            if (info.Length > 65 * 1024 * 1024)
                throw new InvalidDataException("Resource update state exceeds the size limit.");
            var json = File.ReadAllText(_statePath, new UTF8Encoding(false, true));
            // 先反序列化到「包装类型」而不是直接反序列化成 ResourceUpdateState：
            // 清单必须以字符串原样保存，否则 JsonUtility 会丢失 null 与空字符串的区别。
            var state = JsonUtility.FromJson<ResourceUpdateStateData>(json)
                ?? throw new InvalidDataException("Resource update state could not be deserialized.");
            if (state.SchemaVersion != ResourceVersionManifest.CurrentSchemaVersion)
                throw new InvalidDataException("Resource update state schema is not supported.");
            return new ResourceUpdateState
            {
                SchemaVersion = state.SchemaVersion,
                Active = ReadManifest(state.Active),
                Previous = ReadManifest(state.Previous),
                PendingActivation = ReadManifest(state.PendingActivation)
            };
        }

        /// <summary>
        /// 原子化保存状态。先写临时文件再替换，避免进程被杀时留下半截 JSON。
        /// </summary>
        /// <param name="state">要保存的状态，不能为 null。</param>
        /// <exception cref="ArgumentNullException">状态为 null 时抛出。</exception>
        /// <remarks>
        /// 这是热更安全性的关键一环：如果直接覆盖写，掉电后状态文件会变成空文件，
        /// 而空文件被解析成「没有任何版本」，玩家会丢失已下载的进度，甚至把 Active 指针清掉导致回退到随包资源。
        /// </remarks>
        public void Save(ResourceUpdateState state)
        {
            if (state == null)
                throw new ArgumentNullException(nameof(state));
            // 目录可能不存在（首次保存），必须先建。这里不做存在性判断，CreateDirectory 本身幂等。
            var directory = Path.GetDirectoryName(_statePath)!;
            Directory.CreateDirectory(directory);
            // 临时文件带随机后缀：同一包名的两个进程同时写不会互相踩，也不会有人在读时读到一个半成品。
            var temporaryPath = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, JsonUtility.ToJson(new ResourceUpdateStateData
                {
                    SchemaVersion = state.SchemaVersion,
                    Active = state.Active?.ToJson() ?? string.Empty,
                    Previous = state.Previous?.ToJson() ?? string.Empty,
                    PendingActivation = state.PendingActivation?.ToJson() ?? string.Empty
                }, prettyPrint: true), new UTF8Encoding(false));
                // 已有旧文件走 File.Replace（操作系统层面保证替换的原子性），否则直接改名即可。
                if (File.Exists(_statePath))
                    File.Replace(temporaryPath, _statePath, null);
                else
                    File.Move(temporaryPath, _statePath);
            }
            // 无论成功与否都清理临时文件。成功路径下临时文件已被移走，File.Exists 为 false，这里只是兜底，
            // 防止 Replace/Move 抛异常后残留垃圾文件把玩家磁盘占满。
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        /// <summary>把状态里内嵌的清单 JSON 反序列化成对象；空字符串表示该槽位没有版本。</summary>
        /// <param name="json">清单 JSON，可为空。</param>
        /// <returns>解析出的清单；输入为空时为 null。</returns>
        /// <exception cref="InvalidDataException">JSON 非法且无法反序列化时抛出。</exception>
        private static ResourceVersionManifest? ReadManifest(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return JsonUtility.FromJson<ResourceVersionManifest>(json)
                ?? throw new InvalidDataException("Resource update state contains an invalid manifest.");
        }

        /// <summary>
        /// 落盘用的中间结构。存在的唯一理由：<see cref="JsonUtility"/> 无法序列化「对象里再套一段想保持原样的 JSON」，
        /// 所以三个清单先各自序列化成字符串再嵌进来。
        /// </summary>
        /// <remarks>
        /// 用 private 嵌套类可以保证它不会泄漏到公共 API，同时让 <see cref="JsonUtility"/> 能通过反射访问字段。
        /// </remarks>
        [Serializable]
        private sealed class ResourceUpdateStateData
        {
            /// <summary>状态格式版本。</summary>
            public int SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion;
            /// <summary>生效版本的清单 JSON，空字符串表示无。</summary>
            public string Active = string.Empty;
            /// <summary>回滚版本的清单 JSON，空字符串表示无。</summary>
            public string Previous = string.Empty;
            /// <summary>待激活版本的清单 JSON，空字符串表示无。</summary>
            public string PendingActivation = string.Empty;
        }

        /// <summary>
        /// 校验资源包名是否可安全用于文件路径。
        /// </summary>
        /// <param name="packageName">待校验的包名。</param>
        /// <exception cref="ArgumentException">包名为空、超长、含非法文件名字符或路径穿越片段时抛出。</exception>
        /// <remarks>
        /// 同时检查 <c>/</c>、<c>\</c> 与 <c>..</c>：不同平台的 <c>GetInvalidFileNameChars</c> 覆盖范围不一样，
        /// 例如在 Windows 上 <c>/</c> 是合法文件名字符，但拼进 Unity 的路径后会被当成目录分隔符。
        /// 100 字符的上限来自 Android 单级目录名限制。
        /// </remarks>
        internal static void ValidatePackageName(string packageName)
        {
            if (string.IsNullOrWhiteSpace(packageName) || packageName.Length > 100 ||
                packageName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                packageName.Contains('/') || packageName.Contains('\\') || packageName.Contains("..", StringComparison.Ordinal) ||
                packageName is "." or "..")
                throw new ArgumentException("Resource package name is invalid.", nameof(packageName));
        }
    }
}
