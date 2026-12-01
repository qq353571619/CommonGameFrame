#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    public sealed class HybridClrBuildHook : IHotUpdateBuildHook
    {
        private const string PrebuildTypeName = "HybridCLR.Commands.PrebuildCommand";
        private const string SettingsTypeName = "HybridCLR.Settings.HybridCLRSettings";
        private const string SettingsUtilTypeName = "HybridCLR.SettingsUtil";

        public string Id => "HybridCLR";

        public void Validate(HotUpdateBuildContext context)
        {
            var prebuild = RequireType(PrebuildTypeName);
            var generate = prebuild.GetMethod("GenerateAll", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
                ?? throw new InvalidOperationException("HybridCLR v9 PrebuildCommand.GenerateAll() was not found.");
            if (generate.ReturnType != typeof(void))
                throw new InvalidOperationException("HybridCLR GenerateAll must be a parameterless void method.");

            var settings = RequireType(SettingsTypeName);
            RequireMember(settings, "enable", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "hotUpdateAssemblies", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "hotUpdateAssemblyDefinitions", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "preserveHotUpdateAssemblies", BindingFlags.Public | BindingFlags.Instance);
            RequireMember(settings, "externalHotUpdateAssembliyDirs", BindingFlags.Public | BindingFlags.Instance);
            _ = settings.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
                ?? throw new InvalidOperationException("HybridCLRSettings.Save() was not found.");
            RequireType(SettingsUtilTypeName);
        }

        public HotUpdateBuildArtifacts Generate(HotUpdateBuildContext context)
        {
            Validate(context);
            var settingsType = RequireType(SettingsTypeName);
            var instanceProperty = settingsType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("HybridCLRSettings.instance was not found.");
            var settings = instanceProperty.GetValue(null)
                ?? throw new InvalidOperationException("HybridCLRSettings.instance is unavailable.");
            var fields = new[]
            {
                "enable",
                "hotUpdateAssemblies",
                "hotUpdateAssemblyDefinitions",
                "preserveHotUpdateAssemblies",
                "externalHotUpdateAssembliyDirs"
            }.ToDictionary(name => name, name => RequireField(settingsType, name));
            var originalValues = fields.ToDictionary(pair => pair.Key, pair => pair.Value.GetValue(settings));
            var assemblyNames = context.Profile.Assemblies
                .Where(assembly => assembly != null && assembly.Enabled)
                .Select(assembly => assembly.AssemblyName.Trim())
                .ToArray();

            try
            {
                fields["enable"].SetValue(settings, true);
                fields["hotUpdateAssemblies"].SetValue(settings, assemblyNames);
                fields["hotUpdateAssemblyDefinitions"].SetValue(settings, EmptyArray(fields["hotUpdateAssemblyDefinitions"].FieldType));
                fields["preserveHotUpdateAssemblies"].SetValue(settings, Array.Empty<string>());
                fields["externalHotUpdateAssembliyDirs"].SetValue(settings, Array.Empty<string>());
                Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));

                var prebuild = RequireType(PrebuildTypeName);
                Invoke(prebuild.GetMethod("GenerateAll", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));

                var outputDirectory = GetOutputDirectory(context.Target);
                Directory.CreateDirectory(outputDirectory);
                var assemblyPaths = assemblyNames
                    .Select(name => Path.Combine(outputDirectory, name + ".dll"))
                    .ToArray();
                var missing = assemblyPaths.Where(path => !File.Exists(path)).ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException($"HybridCLR did not produce hot update assembl(ies): {string.Join(", ", missing)}.");

                var metadataPaths = Directory.Exists(GetMetadataDirectory(context.Target))
                    ? Directory.GetFiles(GetMetadataDirectory(context.Target), "*.dll", SearchOption.TopDirectoryOnly)
                        .Where(path => !assemblyNames.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase))
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : Array.Empty<string>();
                AssetDatabase.Refresh();
                return new HotUpdateBuildArtifacts(
                    assemblyPaths,
                    metadataPaths,
                    manifestPath: null,
                    codePackagePath: outputDirectory,
                    restore: () => Restore(settingsType, settings, fields, originalValues));
            }
            catch
            {
                Restore(settingsType, settings, fields, originalValues);
                throw;
            }
        }

        public void Disable()
        {
            var settingsType = FindType(SettingsTypeName);
            if (settingsType == null)
                return;
            var instanceProperty = settingsType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static);
            var settings = instanceProperty?.GetValue(null);
            var enable = settingsType.GetField("enable", BindingFlags.Public | BindingFlags.Instance);
            if (settings == null || enable == null)
                return;
            enable.SetValue(settings, false);
            Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));
        }

        private static string GetOutputDirectory(BuildTarget target)
        {
            var settingsUtil = RequireType(SettingsUtilTypeName);
            var method = settingsUtil.GetMethod("GetHotUpdateDllsOutputDirByTarget", BindingFlags.Public | BindingFlags.Static);
            if (method != null && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(BuildTarget))
                return (string)Invoke(method, target)!;
            return Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "Library", "HybridCLR", "HotUpdateDlls", target.ToString());
        }

        private static string GetMetadataDirectory(BuildTarget target)
        {
            var settingsUtil = RequireType(SettingsUtilTypeName);
            var method = settingsUtil.GetMethod("GetAssembliesPostIl2CppStripOutputDirByTarget", BindingFlags.Public | BindingFlags.Static);
            if (method != null && method.GetParameters().Length == 1 && method.GetParameters()[0].ParameterType == typeof(BuildTarget))
                return (string)Invoke(method, target)!;
            return Path.Combine(Directory.GetParent(Application.dataPath)!.FullName, "Library", "HybridCLR", "AssembliesPostIl2CppStrip", target.ToString());
        }

        private static void Restore(
            Type settingsType,
            object settings,
            IReadOnlyDictionary<string, FieldInfo> fields,
            IReadOnlyDictionary<string, object?> originalValues)
        {
            foreach (var pair in fields)
                pair.Value.SetValue(settings, originalValues[pair.Key]);
            Invoke(settingsType.GetMethod("Save", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null));
        }

        private static Array EmptyArray(Type arrayType)
        {
            var elementType = arrayType.GetElementType()
                ?? throw new InvalidOperationException($"HybridCLR setting '{arrayType.Name}' is not an array.");
            return Array.CreateInstance(elementType, 0);
        }

        private static MemberInfo RequireMember(Type type, string name, BindingFlags flags)
            => type.GetMember(name, flags).FirstOrDefault()
                ?? throw new InvalidOperationException($"HybridCLR type '{type.FullName}' does not expose '{name}'.");

        private static FieldInfo RequireField(Type type, string name)
            => type.GetField(name, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"HybridCLR type '{type.FullName}' does not expose field '{name}'.");

        private static Type RequireType(string name)
            => FindType(name)
                ?? throw new InvalidOperationException($"HybridCLR type '{name}' was not found. Install and initialize com.code-philosophy.hybridclr before enabling hot update.");

        private static Type? FindType(string name)
            => AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType(name, throwOnError: false))
                .FirstOrDefault(type => type != null);

        private static object? Invoke(MethodInfo? method, params object?[] arguments)
        {
            if (method == null)
                throw new InvalidOperationException("Required HybridCLR method was not found.");
            try
            {
                return method.Invoke(null, arguments);
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                throw exception.InnerException;
            }
        }
    }
}
