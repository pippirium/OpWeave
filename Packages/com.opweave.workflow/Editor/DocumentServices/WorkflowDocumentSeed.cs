#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Text;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.DocumentServices
{
    /// <summary>
    /// The merge base a first write uses when the target path holds no
    /// document: the caller supplies the owned keys and the seed the rest
    /// — schemaVersion 1.0, the WF id and title derived from the backing
    /// asset name — the only non-owned content a brand-new workflow can
    /// carry when there is no file to inherit it from.
    /// </summary>
    internal static class WorkflowDocumentSeed
    {
        /// <summary>
        /// Creates the seed document for a write linked to
        /// <paramref name="assetPath"/> — the WF id and title derive from
        /// the asset file's stem.
        /// </summary>
        internal static Result<WorkflowDocument> Create(string assetPath)
        {
            var stem = Path.GetFileNameWithoutExtension(assetPath);
            return WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = WorkflowIdFor(stem),
                Title = stem,
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            });
        }

        // A WF id (SPEC §A4: [a-z0-9] runs joined by . _ -, at most 128
        // characters) derived from the asset name: lowercased, every run
        // of other characters collapsed to a single '-'. A name that
        // yields nothing falls back to "workflow".
        private static string WorkflowIdFor(string? stem)
        {
            var builder = new StringBuilder();
            var separator = false;
            if (stem is not null)
            {
                foreach (var raw in stem)
                {
                    var c = char.ToLowerInvariant(raw);
                    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                    {
                        if (separator &&
                            builder.Length != 0 &&
                            builder.Length < IdGrammar.WorkflowIdMaxLength - 1)
                        {
                            builder.Append('-');
                        }
                        separator = false;
                        if (builder.Length < IdGrammar.WorkflowIdMaxLength)
                        {
                            builder.Append(c);
                        }
                    }
                    else if (builder.Length != 0)
                    {
                        separator = true;
                    }
                }
            }
            return builder.Length == 0 ? "workflow" : builder.ToString();
        }
    }
}
