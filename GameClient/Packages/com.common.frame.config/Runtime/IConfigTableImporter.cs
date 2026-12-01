#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Config
{
    public sealed class ConfigImportContext
    {
        internal ConfigImportContext(
            ConfigTableDefinition definition,
            string jsonText,
            IReadOnlyDictionary<string, string> jsonFiles)
        {
            Definition = definition;
            TableType = definition.TableType ?? throw new ArgumentException("The table type is invalid.", nameof(definition));
            JsonText = jsonText;
            JsonFiles = jsonFiles;
        }

        public ConfigTableDefinition Definition { get; }
        public Type TableType { get; }
        public string JsonText { get; }
        public IReadOnlyDictionary<string, string> JsonFiles { get; }
    }

    public interface IConfigTableImporter
    {
        string Id { get; }
        void Validate(ConfigTableDefinition definition, ICollection<string> errors);
        Task<object> ImportAsync(ConfigImportContext context, CancellationToken cancellationToken);
    }

    public static class ConfigImporterIds
    {
        public const string Luban = "Luban";
    }
}
