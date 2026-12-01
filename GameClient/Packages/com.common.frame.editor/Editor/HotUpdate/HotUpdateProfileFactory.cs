#nullable enable

using System.IO;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// 热更配置工厂。负责定位或按默认值创建 <see cref="HotUpdateProfile"/> 资产。
    /// </summary>
    /// <remarks>
    /// 存在的理由与 <c>ModuleCatalogFactory</c> 相同：让「工程里还没有这份配置」
    /// 不成为一个需要人工介入的前置条件。新克隆的工程可以直接构建，
    /// 缺失的资产会在第一次访问时被创建为「热更关闭」的默认配置。
    /// <para>
    /// 路径是硬编码常量而非可配置项：配置资产的位置必须全局唯一且稳定，
    /// 允许移动会让「构建时读的」与「Inspector 改的」变成两份不同的文件。
    /// </para>
    /// </remarks>
    public static class HotUpdateProfileFactory
    {
        /// <summary>配置资产的固定路径。与 <c>ModuleCatalog</c> 同处一个配置目录，便于统一管理。</summary>
        public const string ProfilePath = ModuleCatalogFactory.ConfigDirectory + "/HotUpdateProfile.asset";

        /// <summary>
        /// 加载热更配置；不存在时按默认值创建并落盘。
        /// </summary>
        /// <returns>始终返回一个可用实例。</returns>
        /// <remarks>
        /// 不缓存结果：资产可能在编辑器会话中被删除或替换，
        /// 每次都从 <see cref="AssetDatabase"/> 读取能保证拿到的是当前真实状态。
        /// <see cref="AssetDatabase"/> 自身有资产缓存，重复读取的开销可以忽略。
        /// </remarks>
        public static HotUpdateProfile Load()
        {
            var profile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(ProfilePath);
            if (profile != null)
                return profile;

            // 配置目录可能不存在（全新工程）。CreateAsset 要求父目录已存在，必须先建。
            Directory.CreateDirectory(ModuleCatalogFactory.ConfigDirectory);
            profile = ScriptableObject.CreateInstance<HotUpdateProfile>();
            AssetDatabase.CreateAsset(profile, ProfilePath);
            // 立即落盘：否则后续构建步骤读到的可能仍是「资产尚在内存中」的状态。
            AssetDatabase.SaveAssets();
            return profile;
        }
    }
}
