#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Frame.Core
{
    public static class HotUpdateManifestReader
    {
        private const int MaximumManifestBytes = 8 * 1024 * 1024;

        public static HotUpdateManifest Read(string manifestPath, RuntimePlatform platform)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
                throw new ArgumentNullException(nameof(manifestPath));
            var info = new FileInfo(manifestPath);
            if (!info.Exists)
                throw new FileNotFoundException("Hot update manifest was not found.", manifestPath);
            if (info.Length > MaximumManifestBytes)
                throw new InvalidDataException("Hot update manifest exceeds the maximum supported size.");

            var json = File.ReadAllText(manifestPath, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
            JsonSchemaScanner.Validate(json);
            var manifest = JsonUtility.FromJson<HotUpdateManifest>(json);
            if (manifest == null)
                throw new InvalidDataException("Hot update manifest could not be deserialized.");
            Validate(manifest, platform);
            return manifest;
        }

        public static void Validate(HotUpdateManifest manifest, RuntimePlatform platform)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (manifest.SchemaVersion != 1)
                throw new InvalidDataException($"Unsupported hot update manifest schema version '{manifest.SchemaVersion}'.");
            HotUpdatePackagePaths.ValidateVersion(manifest.Version);
            if (manifest.BuildNumber <= 0)
                throw new InvalidDataException("Hot update manifest BuildNumber must be greater than zero.");
            if (!string.Equals(manifest.Target, platform.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Hot update manifest target '{manifest.Target}' does not match runtime platform '{platform}'.");
            HotUpdatePackagePaths.ValidateCodePackageName(manifest.CodePackageName);
            if (manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.FailFast) &&
                manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.BundledFallback) &&
                manifest.FailurePolicy != nameof(HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures))
                throw new InvalidDataException($"Hot update manifest has an invalid failure policy '{manifest.FailurePolicy}'.");
            if (manifest.Assemblies == null || manifest.Assemblies.Length == 0)
                throw new InvalidDataException("Hot update manifest must declare at least one assembly.");
            if (manifest.Metadata == null)
                throw new InvalidDataException("Hot update manifest Metadata must be an array.");

            var assemblies = new Dictionary<string, HotUpdateAssemblyManifest>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in manifest.Assemblies)
            {
                if (assembly == null)
                    throw new InvalidDataException("Hot update manifest contains a null assembly entry.");
                ValidateAssemblyName(assembly.AssemblyName);
                if (!assemblies.TryAdd(assembly.AssemblyName, assembly))
                    throw new InvalidDataException($"Duplicate hot update assembly '{assembly.AssemblyName}'.");
                ValidateFile(assembly, assembly.AssemblyName + ".dll");
                if (!fileNames.Add(assembly.FileName))
                    throw new InvalidDataException($"Duplicate hot update file name '{assembly.FileName}'.");
                if (assembly.Dependencies == null)
                    throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' Dependencies must be an array.");
                if (assembly.Modules == null)
                    throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' Modules must be an array.");
            }

            foreach (var assembly in manifest.Assemblies)
            {
                var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dependency in assembly.Dependencies)
                {
                    ValidateAssemblyName(dependency);
                    if (string.Equals(dependency, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' cannot depend on itself.");
                    if (!dependencies.Add(dependency))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' repeats dependency '{dependency}'.");
                    if (!assemblies.ContainsKey(dependency))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' depends on missing hot update assembly '{dependency}'.");
                }
            }
            ValidateAssemblyGraph(manifest.Assemblies);

            foreach (var metadata in manifest.Metadata)
            {
                if (metadata == null)
                    throw new InvalidDataException("Hot update manifest contains a null metadata entry.");
                ValidateAssemblyName(metadata.AssemblyName);
                if (assemblies.ContainsKey(metadata.AssemblyName))
                    throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' is also declared as a hot update assembly.");
                ValidateFile(metadata, metadata.AssemblyName + ".dll");
                if (!fileNames.Add(metadata.FileName))
                    throw new InvalidDataException($"Duplicate hot update file name '{metadata.FileName}'.");
            }

            var moduleIds = new HashSet<string>(StringComparer.Ordinal);
            var modulesById = new Dictionary<string, ModuleDescriptor>(StringComparer.Ordinal);
            foreach (var assembly in manifest.Assemblies)
            {
                foreach (var module in assembly.Modules)
                {
                    if (module == null || string.IsNullOrWhiteSpace(module.Id))
                        throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' contains a module without an Id.");
                    if (!moduleIds.Add(module.Id))
                        throw new InvalidDataException($"Duplicate hot update module Id '{module.Id}'.");
                    if (!string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Hot update module '{module.Id}' must reference its owning assembly '{assembly.AssemblyName}'.");
                    if (string.IsNullOrWhiteSpace(module.TypeName))
                        throw new InvalidDataException($"Hot update module '{module.Id}' has no serialized type.");
                    if (module.Dependencies == null)
                        throw new InvalidDataException($"Hot update module '{module.Id}' Dependencies must be an array.");
                    modulesById.Add(module.Id, module);
                }
            }
            ValidateHotModuleCycles(modulesById);
        }

        private static void ValidateAssemblyName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
                throw new InvalidDataException($"Hot update assembly name '{name}' is invalid.");
        }

        private static void ValidateFile(HotUpdateAssemblyManifest assembly, string expectedFileName)
        {
            if (!string.Equals(assembly.FileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' must use file name '{expectedFileName}'.");
            if (!HotUpdatePackagePaths.IsSha256(assembly.Sha256))
                throw new InvalidDataException($"Hot update assembly '{assembly.AssemblyName}' has an invalid SHA256 hash.");
        }

        private static void ValidateFile(HotUpdateMetadataManifest metadata, string expectedFileName)
        {
            if (!string.Equals(metadata.FileName, expectedFileName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' must use file name '{expectedFileName}'.");
            if (!HotUpdatePackagePaths.IsSha256(metadata.Sha256))
                throw new InvalidDataException($"AOT metadata assembly '{metadata.AssemblyName}' has an invalid SHA256 hash.");
        }

        private static void ValidateAssemblyGraph(IReadOnlyList<HotUpdateAssemblyManifest> assemblies)
        {
            var byName = assemblies.ToDictionary(assembly => assembly.AssemblyName, StringComparer.OrdinalIgnoreCase);
            var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in byName.Keys)
                VisitAssembly(name, byName, state);
        }

        private static void VisitAssembly(
            string name,
            IReadOnlyDictionary<string, HotUpdateAssemblyManifest> byName,
            Dictionary<string, int> state)
        {
            if (state.TryGetValue(name, out var current) && current == 2)
                return;
            if (state.TryGetValue(name, out current) && current == 1)
                throw new InvalidDataException($"Hot update assembly dependency cycle includes '{name}'.");
            state[name] = 1;
            foreach (var dependency in byName[name].Dependencies)
                VisitAssembly(dependency, byName, state);
            state[name] = 2;
        }

        private static void ValidateHotModuleCycles(IReadOnlyDictionary<string, ModuleDescriptor> modulesById)
        {
            var state = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in modulesById.Keys)
                VisitModule(id, modulesById, state);
        }

        private static void VisitModule(
            string id,
            IReadOnlyDictionary<string, ModuleDescriptor> modulesById,
            Dictionary<string, int> state)
        {
            if (state.TryGetValue(id, out var current) && current == 2)
                return;
            if (state.TryGetValue(id, out current) && current == 1)
                throw new InvalidDataException($"Hot update module dependency cycle includes '{id}'.");
            state[id] = 1;
            foreach (var dependency in modulesById[id].Dependencies)
            {
                if (modulesById.ContainsKey(dependency))
                    VisitModule(dependency, modulesById, state);
            }
            state[id] = 2;
        }

        private sealed class JsonSchemaScanner
        {
            private readonly string _json;
            private int _index;

            private JsonSchemaScanner(string json) => _json = json;

            public static void Validate(string json)
            {
                var scanner = new JsonSchemaScanner(json);
                scanner.ScanDocument();
            }

            private void ScanDocument()
            {
                SkipWhitespace();
                ScanValue(string.Empty);
                SkipWhitespace();
                if (_index != _json.Length)
                    throw new InvalidDataException("Hot update manifest contains trailing JSON content.");
            }

            private void ScanValue(string path)
            {
                SkipWhitespace();
                if (_index >= _json.Length)
                    throw new InvalidDataException("Hot update manifest contains incomplete JSON.");
                if (_json[_index] == '{')
                {
                    ScanObject(path);
                    return;
                }
                if (_json[_index] == '[')
                {
                    ScanArray(path);
                    return;
                }
                if (_json[_index] == '"')
                {
                    ReadString();
                    return;
                }
                ScanPrimitive();
            }

            private void ScanObject(string path)
            {
                Expect('{');
                var names = new HashSet<string>(StringComparer.Ordinal);
                SkipWhitespace();
                if (Consume('}'))
                    return;
                while (true)
                {
                    SkipWhitespace();
                    var name = ReadString();
                    if (!names.Add(name))
                        throw new InvalidDataException($"Hot update manifest contains duplicate field '{name}'.");
                    if (!AllowedFields(path).Contains(name))
                        throw new InvalidDataException($"Hot update manifest contains unknown field '{name}' at '{path}'.");
                    SkipWhitespace();
                    Expect(':');
                    ScanValue(path.Length == 0 ? "." + name : path + "." + name);
                    SkipWhitespace();
                    if (Consume('}'))
                        return;
                    Expect(',');
                }
            }

            private void ScanArray(string path)
            {
                Expect('[');
                SkipWhitespace();
                if (Consume(']'))
                    return;
                while (true)
                {
                    ScanValue(path + "[]");
                    SkipWhitespace();
                    if (Consume(']'))
                        return;
                    Expect(',');
                }
            }

            private string ReadString()
            {
                Expect('"');
                var start = _index;
                while (_index < _json.Length)
                {
                    var character = _json[_index++];
                    if (character == '\\')
                    {
                        if (_index >= _json.Length)
                            break;
                        _index++;
                        continue;
                    }
                    if (character == '"')
                        return _json.Substring(start, _index - start - 1);
                }
                throw new InvalidDataException("Hot update manifest contains an unterminated string.");
            }

            private void ScanPrimitive()
            {
                var start = _index;
                while (_index < _json.Length && ",]} \t\r\n".IndexOf(_json[_index]) < 0)
                    _index++;
                if (_index == start)
                    throw new InvalidDataException("Hot update manifest contains an invalid JSON value.");
            }

            private void SkipWhitespace()
            {
                while (_index < _json.Length && " \t\r\n".IndexOf(_json[_index]) >= 0)
                    _index++;
            }

            private bool Consume(char character)
            {
                if (_index < _json.Length && _json[_index] == character)
                {
                    _index++;
                    return true;
                }
                return false;
            }

            private void Expect(char character)
            {
                if (!Consume(character))
                    throw new InvalidDataException($"Hot update manifest expected '{character}' at JSON offset {_index}.");
            }

            private static HashSet<string> AllowedFields(string path) => path switch
            {
                "" => new(StringComparer.Ordinal)
                {
                    "SchemaVersion", "Version", "BuildNumber", "Target", "CodePackageName", "FailurePolicy", "Assemblies", "Metadata"
                },
                ".Assemblies[]" => new(StringComparer.Ordinal)
                {
                    "AssemblyName", "FileName", "Sha256", "Dependencies", "Modules"
                },
                ".Assemblies[].Modules[]" => new(StringComparer.Ordinal)
                {
                    "Id", "TypeName", "AssemblyName", "InitializeOrder", "Dependencies"
                },
                ".Metadata[]" => new(StringComparer.Ordinal)
                {
                    "AssemblyName", "FileName", "Sha256"
                },
                _ => throw new InvalidDataException($"Hot update manifest contains an unexpected object at '{path}'.")
            };
        }
    }
}
