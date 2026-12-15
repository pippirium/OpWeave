#nullable enable

using System;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// The graph-bound half of the SG-17 document save: the one entry
    /// that needs the <see cref="OpWeaveGraph"/> §H7 export as its
    /// document producer. Every presentation-neutral primitive — the
    /// disk read representation, raw-byte/SHA-256 revision handling,
    /// UTF-8 decoding, the canonical+layout projection hash, byte-exact
    /// output construction and carry, the §H7 item 3 publish primitives
    /// and the guarded save itself — lives in
    /// <see cref="WorkflowDocumentFile"/> so a document-native surface
    /// consumes the identical code (T-W5.3-17).
    /// </summary>
    internal static class GraphJsonFile
    {
        /// <summary>
        /// Saves <paramref name="graph"/> as <c>.opweave.json</c> at
        /// <paramref name="path"/> under the SG-17 overwrite rules.
        /// <paramref name="baseline"/> is the document the graph was last
        /// synced with; its CanonicalWorkflow hash is the reference the
        /// on-disk file is checked against. The merged document is the
        /// graph's §H7 export over the non-owned source the guard picks —
        /// the current on-disk document when it exists and parses, the
        /// baseline otherwise.
        /// </summary>
        /// <paramref name="beforeReplace"/> is a test seam invoked with
        /// the destination path on every replace attempt, after the
        /// destination's bytes were re-verified against the bytes this
        /// call read and immediately before the replace.
        /// <exception cref="ArgumentNullException">Any argument is null.</exception>
        internal static DocumentSaveResult SaveToFile(
            OpWeaveGraph graph,
            string path,
            WorkflowDocument baseline,
            bool explicitOverwrite,
            Action<string>? beforeReplace = null)
        {
            if (graph is null)
            {
                throw new ArgumentNullException(nameof(graph));
            }
            return WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwnedSource => GraphJsonConverter.Export(graph, nonOwnedSource),
                explicitOverwrite,
                beforeReplace);
        }
    }
}
