#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Scripting;

namespace Frame.Config
{
    [Preserve]
    public sealed class LubanConfigImporter : IConfigTableImporter
    {
        private const BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;
        private const BindingFlags PublicStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.FlattenHierarchy;

        public string Id => ConfigImporterIds.Luban;

        [Preserve]
        public void Validate(ConfigTableDefinition definition, ICollection<string> errors)
        {
            if (definition.TableType == null)
            {
                errors.Add($"Table '{definition.Name}' has no resolvable Luban type.");
                return;
            }

            if (!Supports(definition.TableType))
            {
                errors.Add($"Luban type '{definition.TableType.FullName}' needs a parameterless constructor with public LoadFromJson, a string/JSON-node constructor, or a Tables(Func<string, JSONNode>) constructor.");
            }
        }

        [Preserve]
        public Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Supports(context.TableType))
                throw new InvalidOperationException($"Luban type '{context.TableType.FullName}' is not supported by the built-in importer.");

            try
            {
                return Task.FromResult(Import(context));
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                throw exception.InnerException;
            }
        }

        private static bool Supports(Type type)
        {
            var constructor = type.GetConstructor(Type.EmptyTypes);
            var loadMethod = FindLoadMethod(type);
            if (constructor != null && loadMethod != null && IsSupportedLoadParameter(loadMethod.GetParameters()[0].ParameterType))
                return true;

            foreach (var candidate in type.GetConstructors(PublicInstance))
            {
                var parameters = candidate.GetParameters();
                if (parameters.Length != 1)
                    continue;

                var parameterType = parameters[0].ParameterType;
                if (parameterType == typeof(string) || FindParseMethod(parameterType) != null)
                    return true;
                if (TryGetJsonLoaderType(parameterType, out _))
                    return true;
            }

            return false;
        }

        private static object Import(ConfigImportContext context)
        {
            var type = context.TableType;
            var constructor = type.GetConstructor(Type.EmptyTypes);
            var loadMethod = FindLoadMethod(type);
            if (constructor != null && loadMethod != null && IsSupportedLoadParameter(loadMethod.GetParameters()[0].ParameterType))
            {
                var table = constructor.Invoke(null);
                var parameterType = loadMethod.GetParameters()[0].ParameterType;
                var argument = parameterType == typeof(string)
                    ? context.JsonText
                    : ParseJson(parameterType, context.JsonText);
                var result = loadMethod.Invoke(table, new[] { argument });
                return result is object returnedTable && type.IsInstanceOfType(returnedTable)
                    ? returnedTable
                    : table;
            }

            foreach (var candidate in type.GetConstructors(PublicInstance))
            {
                var parameters = candidate.GetParameters();
                if (parameters.Length != 1)
                    continue;

                var parameterType = parameters[0].ParameterType;
                object argument;
                if (parameterType == typeof(string))
                {
                    argument = context.JsonText;
                }
                else if (TryGetJsonLoaderType(parameterType, out var nodeType))
                {
                    var loader = new JsonNodeLoader(context.JsonFiles, nodeType);
                    var typedLoadMethod = typeof(JsonNodeLoader)
                        .GetMethod(nameof(JsonNodeLoader.LoadTyped), PublicInstance)!
                        .MakeGenericMethod(nodeType);
                    argument = Delegate.CreateDelegate(parameterType, loader, typedLoadMethod);
                }
                else if (FindParseMethod(parameterType) != null)
                {
                    argument = ParseJson(parameterType, context.JsonText);
                }
                else
                {
                    continue;
                }

                return candidate.Invoke(new[] { argument });
            }

            throw new InvalidOperationException($"No supported Luban JSON constructor or load method was found on '{type.FullName}'.");
        }

        private static MethodInfo? FindLoadMethod(Type type)
        {
            var methods = type.GetMethods(PublicInstance)
                .Where(method => method.Name == "LoadFromJson")
                .Where(method => method.GetParameters().Length == 1)
                .ToArray();

            return methods.FirstOrDefault(method => IsSupportedLoadParameter(method.GetParameters()[0].ParameterType));
        }

        private static bool IsSupportedLoadParameter(Type type)
            => type == typeof(string) || FindParseMethod(type) != null;

        private static object ParseJson(Type nodeType, string json)
        {
            var parseMethod = FindParseMethod(nodeType)
                ?? throw new InvalidOperationException($"JSON node type '{nodeType.FullName}' has no public static Parse(string), Load(string) or FromJson(string) method.");
            return parseMethod.Invoke(null, new object[] { json })
                ?? throw new InvalidOperationException($"JSON parser '{parseMethod.DeclaringType?.FullName}.{parseMethod.Name}' returned null.");
        }

        private static MethodInfo? FindParseMethod(Type type)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var name in new[] { "Parse", "Load", "FromJson" })
                {
                    var method = current.GetMethod(name, PublicStatic, binder: null, types: new[] { typeof(string) }, modifiers: null);
                    if (method != null && !method.IsGenericMethodDefinition)
                        return method;
                }
            }

            return null;
        }

        private static bool TryGetJsonLoaderType(Type type, out Type nodeType)
        {
            nodeType = null!;
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Func<,>))
                return false;

            var arguments = type.GetGenericArguments();
            if (arguments[0] != typeof(string) || FindParseMethod(arguments[1]) == null)
                return false;

            nodeType = arguments[1];
            return true;
        }

        [Preserve]
        private sealed class JsonNodeLoader
        {
            private readonly IReadOnlyDictionary<string, string> _jsonFiles;
            private readonly Type _nodeType;

            internal JsonNodeLoader(IReadOnlyDictionary<string, string> jsonFiles, Type nodeType)
            {
                _jsonFiles = jsonFiles;
                _nodeType = nodeType;
            }

            [Preserve]
            public TNode LoadTyped<TNode>(string file)
                => (TNode)Load(file);

            [Preserve]
            public object Load(string file)
            {
                if (string.IsNullOrWhiteSpace(file))
                    throw new InvalidOperationException("Luban requested a JSON file with an empty name.");

                if (_jsonFiles.TryGetValue(file, out var exact))
                    return Parse(file, exact);
                var matches = _jsonFiles
                    .Where(pair => FileNamesMatch(pair.Key, file))
                    .Select(pair => pair.Value)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();

                if (matches.Length == 1)
                    return Parse(file, matches[0]);
                if (matches.Length > 1)
                    throw new InvalidOperationException($"Luban requested ambiguous JSON file '{file}'.");

                throw new InvalidOperationException($"Luban requested JSON file '{file}', but it is not listed in the catalog entry. Configured paths: {string.Join(", ", _jsonFiles.Keys)}.");
            }

            private object Parse(string file, string json)
            {
                var parse = FindParseMethod(_nodeType)
                    ?? throw new InvalidOperationException($"JSON node type '{_nodeType.FullName}' has no supported parser.");
                return parse.Invoke(null, new object[] { json })
                    ?? throw new InvalidOperationException($"JSON parser failed for '{file}'.");
            }

            private static bool FileNamesMatch(string path, string requested)
            {
                var normalizedPath = path.Replace('\\', '/');
                var normalizedRequest = requested.Replace('\\', '/');
                if (string.Equals(normalizedPath, normalizedRequest, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(normalizedPath + ".json", normalizedRequest, StringComparison.OrdinalIgnoreCase))
                    return true;

                var pathFile = normalizedPath[(normalizedPath.LastIndexOf('/') + 1)..];
                var requestFile = normalizedRequest[(normalizedRequest.LastIndexOf('/') + 1)..];
                if (string.Equals(pathFile, requestFile, StringComparison.OrdinalIgnoreCase))
                    return true;

                var pathWithoutExtension = RemoveJsonExtension(pathFile);
                var requestWithoutExtension = RemoveJsonExtension(requestFile);
                return string.Equals(pathWithoutExtension, requestWithoutExtension, StringComparison.OrdinalIgnoreCase);
            }

            private static string RemoveJsonExtension(string fileName)
                => fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    ? fileName[..^5]
                    : fileName;
        }
    }
}
