#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace Frame.Resources
{
    public static class ResourceVersionManifestReader
    {
        public static ResourceVersionManifest Read(
            string json,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform,
            string minimumApplicationVersion,
            int maximumBytes = 2 * 1024 * 1024,
            bool checkApplicationCompatibility = true)
        {
            if (json == null)
                throw new ArgumentNullException(nameof(json));
            if (Encoding.UTF8.GetByteCount(json) > maximumBytes)
                throw new InvalidDataException("Resource version manifest exceeds the configured size limit.");
            new JsonSchemaScanner(json).Validate();
            var manifest = JsonUtility.FromJson<ResourceVersionManifest>(json)
                ?? throw new InvalidDataException("Resource version manifest could not be deserialized.");
            Validate(manifest, backend, packageName, platform, minimumApplicationVersion, maximumBytes, checkApplicationCompatibility);
            return manifest;
        }

        public static void Validate(
            ResourceVersionManifest manifest,
            ResourceBackend backend,
            string packageName,
            RuntimePlatform platform,
            string minimumApplicationVersion,
            int maximumBytes = 16 * 1024 * 1024,
            bool checkApplicationCompatibility = true)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            if (manifest.SchemaVersion != ResourceVersionManifest.CurrentSchemaVersion)
                throw new InvalidDataException($"Unsupported resource manifest schema '{manifest.SchemaVersion}'.");
            if (!string.Equals(manifest.Backend, backend.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest backend '{manifest.Backend}' does not match '{backend}'.");
            if (!string.Equals(manifest.PackageName, packageName, StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest package '{manifest.PackageName}' does not match '{packageName}'.");
            if (!string.Equals(manifest.Target, platform.ToString(), StringComparison.Ordinal))
                throw new InvalidDataException($"Resource manifest target '{manifest.Target}' does not match '{platform}'.");
            if (!ResourceVersion.TryParse(manifest.Version, out _))
                throw new InvalidDataException("Resource manifest Version must be a semantic version such as 1.2.0.");
            if (manifest.BuildNumber <= 0 || manifest.Revision <= 0)
                throw new InvalidDataException("Resource manifest BuildNumber and Revision must be greater than zero.");
            var nativeVersion = ResourceVersionManifest.CreateNativeVersion(manifest.Version, manifest.BuildNumber, manifest.Revision);
            var contentPath = ResourceVersionManifest.CreateContentPath(manifest.Version, manifest.BuildNumber, manifest.Revision);
            if (manifest.NativeVersion != nativeVersion || manifest.ContentPath != contentPath)
                throw new InvalidDataException("Resource manifest NativeVersion and ContentPath do not match its immutable release identity.");
            ValidateFileName(manifest.NativeVersion, nameof(manifest.NativeVersion));
            ValidateContentPath(manifest.ContentPath);
            ValidateFileName(manifest.MetadataFileName, nameof(manifest.MetadataFileName));
            if (backend == ResourceBackend.Addressables && manifest.MetadataFileName != $"catalog_{nativeVersion}.json")
                throw new InvalidDataException("Addressables resource metadata must use the versioned JSON catalog name.");
            if (manifest.PublishedAtUtcTicks <= 0)
                throw new InvalidDataException("Resource manifest PublishedAtUtcTicks is required.");
            if (!ResourceVersionManifest.IsSha256(manifest.ManifestSha256))
                throw new InvalidDataException("Resource manifest ManifestSha256 is invalid.");
            if (manifest.Files == null || manifest.Files.Length == 0)
                throw new InvalidDataException("Resource manifest must contain at least one file.");
            if (manifest.Files.Length > 100_000 || Encoding.UTF8.GetByteCount(JsonUtility.ToJson(manifest)) > maximumBytes)
                throw new InvalidDataException("Resource manifest contains too many files or exceeds the size limit.");

            var files = new Dictionary<string, ResourceVersionFile>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var file in manifest.Files)
            {
                if (file == null)
                    throw new InvalidDataException("Resource manifest contains a null file entry.");
                ValidateFileName(file.FileName, nameof(file.FileName));
                if (file.SizeBytes <= 0)
                    throw new InvalidDataException($"Resource file '{file.FileName}' has an invalid size.");
                if (!ResourceVersionManifest.IsSha256(file.Sha256))
                    throw new InvalidDataException($"Resource file '{file.FileName}' has an invalid SHA256 hash.");
                if (!files.TryAdd(file.FileName, file))
                    throw new InvalidDataException($"Resource manifest contains duplicate file '{file.FileName}'.");
                totalBytes = checked(totalBytes + file.SizeBytes);
            }

            if (!files.TryGetValue(manifest.MetadataFileName, out var metadata) ||
                !string.Equals(metadata.Sha256, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Resource manifest metadata file does not match ManifestSha256.");
            if (manifest.FileCount != manifest.Files.Length || manifest.DownloadSizeBytes != totalBytes)
                throw new InvalidDataException("Resource manifest file totals do not match its file list.");

            if (!string.IsNullOrWhiteSpace(manifest.MinimumApplicationVersion))
            {
                if (!ResourceVersion.TryParse(manifest.MinimumApplicationVersion, out var minimum))
                    throw new InvalidDataException("Resource manifest MinimumApplicationVersion is invalid.");
                if (checkApplicationCompatibility)
                {
                    var applicationVersion = Application.version.Split('-', '+')[0];
                    if (!ResourceVersion.TryParse(applicationVersion, out var current) || current < minimum)
                        throw new InvalidDataException(
                            $"Resource content requires application {minimum} or newer; current application is {Application.version}.");
                }
            }
        }

        private static void ValidateFileName(string? value, string field)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 240 ||
                value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                value.Contains('/') || value.Contains('\\') || value.Contains("..", StringComparison.Ordinal) ||
                value is "." or "..")
                throw new InvalidDataException($"Resource manifest {field} '{value}' is not a safe file name.");
        }

        private static void ValidateContentPath(string? contentPath)
        {
            if (string.IsNullOrEmpty(contentPath) || contentPath.Length > 200 || contentPath.Contains('\\') ||
                contentPath.Split('/').Any(segment => string.IsNullOrWhiteSpace(segment) ||
                    segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("Resource manifest ContentPath is not a safe relative directory path.");
        }

        private sealed class JsonSchemaScanner
        {
            private const string RootFields =
                "SchemaVersion,Backend,PackageName,Target,Version,BuildNumber,Revision,NativeVersion,ContentPath,PublishedAtUtcTicks," +
                "MinimumApplicationVersion,Required,MetadataFileName,ManifestSha256,DownloadSizeBytes,FileCount,Files";
            private const string FileFields = "FileName,SizeBytes,Sha256";
            private const int MaximumDepth = 8;
            private readonly string _json;
            private int _index;

            public JsonSchemaScanner(string json) => _json = json;

            public void Validate()
            {
                SkipWhitespace();
                ScanValue(string.Empty, 0);
                SkipWhitespace();
                if (_index != _json.Length)
                    throw new InvalidDataException("Resource manifest contains trailing JSON content.");
            }

            private void ScanValue(string path, int depth)
            {
                if (depth > MaximumDepth)
                    throw new InvalidDataException("Resource manifest JSON nesting exceeds the supported depth.");
                SkipWhitespace();
                if (_index >= _json.Length)
                    throw new InvalidDataException("Resource manifest contains incomplete JSON.");
                if (_json[_index] == '{')
                {
                    ScanObject(path, depth);
                    return;
                }
                if (_json[_index] == '[')
                {
                    ScanArray(path, depth);
                    return;
                }
                if (_json[_index] == '"')
                {
                    ReadString();
                    return;
                }
                ScanPrimitive(path);
            }

            private void ScanObject(string path, int depth)
            {
                Expect('{');
                var allowed = AllowedFields(path);
                var names = new HashSet<string>(StringComparer.Ordinal);
                SkipWhitespace();
                if (Consume('}'))
                    return;
                while (true)
                {
                    SkipWhitespace();
                    var name = ReadString(decoded: true);
                    if (!names.Add(name))
                        throw new InvalidDataException($"Resource manifest contains duplicate field '{name}'.");
                    if (!allowed.Contains(name))
                        throw new InvalidDataException($"Resource manifest contains unknown field '{name}' at '{path}'.");
                    SkipWhitespace();
                    Expect(':');
                    ScanValue(path.Length == 0 ? "." + name : path + "." + name, depth + 1);
                    SkipWhitespace();
                    if (Consume('}'))
                        return;
                    Expect(',');
                }
            }

            private void ScanArray(string path, int depth)
            {
                Expect('[');
                SkipWhitespace();
                if (Consume(']'))
                    return;
                while (true)
                {
                    ScanValue(path + "[]", depth + 1);
                    SkipWhitespace();
                    if (Consume(']'))
                        return;
                    Expect(',');
                }
            }

            private string ReadString(bool decoded = false)
            {
                Expect('"');
                var builder = decoded ? new StringBuilder() : null;
                while (_index < _json.Length)
                {
                    var character = _json[_index++];
                    if (character == '"')
                        return builder?.ToString() ?? string.Empty;
                    if (character < 0x20)
                        throw new InvalidDataException("Resource manifest contains an unescaped control character.");
                    if (character != '\\')
                    {
                        builder?.Append(character);
                        continue;
                    }
                    if (_index >= _json.Length)
                        break;
                    var escape = _json[_index++];
                    if (escape == 'u')
                    {
                        var value = 0;
                        for (var index = 0; index < 4; index++)
                        {
                            if (_index >= _json.Length)
                                throw new InvalidDataException("Resource manifest contains an incomplete Unicode escape.");
                            var digit = _json[_index++];
                            var hex = digit is >= '0' and <= '9' ? digit - '0' :
                                digit is >= 'a' and <= 'f' ? digit - 'a' + 10 :
                                digit is >= 'A' and <= 'F' ? digit - 'A' + 10 : -1;
                            if (hex < 0)
                                throw new InvalidDataException("Resource manifest contains an invalid Unicode escape.");
                            value = value * 16 + hex;
                        }
                        builder?.Append((char)value);
                        continue;
                    }
                    var unescaped = escape switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        '/' => '/',
                        'b' => '\b',
                        'f' => '\f',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => throw new InvalidDataException("Resource manifest contains an invalid string escape.")
                    };
                    builder?.Append(unescaped);
                }
                throw new InvalidDataException("Resource manifest contains an unterminated string.");
            }

            private void ScanPrimitive(string path)
            {
                var start = _index;
                while (_index < _json.Length && ",]} \t\r\n".IndexOf(_json[_index]) < 0)
                    _index++;
                var token = _json.Substring(start, _index - start);
                bool numeric = IsJsonInteger(token) && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
                bool boolean = token is "true" or "false";
                if (token == "null" && (path.EndsWith("[]", StringComparison.Ordinal) || path.EndsWith("Files", StringComparison.Ordinal)))
                    return;
                if (!numeric && !boolean)
                    throw new InvalidDataException($"Resource manifest contains invalid JSON value '{token}'.");
            }

            private static bool IsJsonInteger(string token)
            {
                var index = 0;
                if (index < token.Length && token[index] == '-')
                    index++;
                if (index >= token.Length)
                    return false;
                if (token[index] == '0')
                    index++;
                else if (token[index] is >= '1' and <= '9')
                {
                    while (index < token.Length && token[index] is >= '0' and <= '9')
                        index++;
                }
                else
                    return false;
                return index == token.Length;
            }

            private void SkipWhitespace()
            {
                while (_index < _json.Length && " \t\r\n".IndexOf(_json[_index]) >= 0)
                    _index++;
            }

            private bool Consume(char character)
            {
                if (_index >= _json.Length || _json[_index] != character)
                    return false;
                _index++;
                return true;
            }

            private void Expect(char character)
            {
                if (!Consume(character))
                    throw new InvalidDataException($"Resource manifest expected '{character}' at JSON offset {_index}.");
            }

            private static IReadOnlyCollection<string> AllowedFields(string path) => path switch
            {
                "" => RootFields.Split(','),
                ".Files[]" => FileFields.Split(','),
                _ => throw new InvalidDataException($"Resource manifest contains an unexpected object at '{path}'.")
            };
        }
    }
}
