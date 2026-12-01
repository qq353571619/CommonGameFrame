#nullable enable

using System.IO;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    public static class HotUpdateProfileFactory
    {
        public const string ProfilePath = ModuleCatalogFactory.ConfigDirectory + "/HotUpdateProfile.asset";

        public static HotUpdateProfile Load()
        {
            var profile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(ProfilePath);
            if (profile != null)
                return profile;

            Directory.CreateDirectory(ModuleCatalogFactory.ConfigDirectory);
            profile = ScriptableObject.CreateInstance<HotUpdateProfile>();
            AssetDatabase.CreateAsset(profile, ProfilePath);
            AssetDatabase.SaveAssets();
            return profile;
        }
    }
}
