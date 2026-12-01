#nullable enable

using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    [Serializable]
    public sealed class ResourceUpdateState
    {
        public int SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion;
        public ResourceVersionManifest? Active;
        public ResourceVersionManifest? Previous;
        public ResourceVersionManifest? PendingActivation;
    }

    public sealed class ResourceUpdateStateStore
    {
        private readonly string _statePath;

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

        public string StatePath => _statePath;

        public ResourceUpdateState Load()
        {
            if (!File.Exists(_statePath))
                return new ResourceUpdateState();
            var info = new FileInfo(_statePath);
            if (info.Length > 65 * 1024 * 1024)
                throw new InvalidDataException("Resource update state exceeds the size limit.");
            var json = File.ReadAllText(_statePath, new UTF8Encoding(false, true));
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

        public void Save(ResourceUpdateState state)
        {
            if (state == null)
                throw new ArgumentNullException(nameof(state));
            var directory = Path.GetDirectoryName(_statePath)!;
            Directory.CreateDirectory(directory);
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
                if (File.Exists(_statePath))
                    File.Replace(temporaryPath, _statePath, null);
                else
                    File.Move(temporaryPath, _statePath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private static ResourceVersionManifest? ReadManifest(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return JsonUtility.FromJson<ResourceVersionManifest>(json)
                ?? throw new InvalidDataException("Resource update state contains an invalid manifest.");
        }

        [Serializable]
        private sealed class ResourceUpdateStateData
        {
            public int SchemaVersion = ResourceVersionManifest.CurrentSchemaVersion;
            public string Active = string.Empty;
            public string Previous = string.Empty;
            public string PendingActivation = string.Empty;
        }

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
