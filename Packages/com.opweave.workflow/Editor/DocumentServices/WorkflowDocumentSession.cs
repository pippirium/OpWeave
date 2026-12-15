#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;

namespace OpWeave.DocumentServices
{
    /// <summary>The result of <see cref="WorkflowDocumentSession.ApplyReplacement"/>.</summary>
    internal sealed class DocumentEditResult
    {
        internal DocumentEditResult(
            bool applied,
            bool noOp,
            IReadOnlyList<Diagnostic>? diagnostics,
            WorkflowDocument document)
        {
            Applied = applied;
            NoOp = noOp;
            Diagnostics = diagnostics ?? Array.Empty<Diagnostic>();
            Document = document;
        }

        /// <summary>A new immutable document was adopted as the session's current.</summary>
        internal bool Applied { get; }

        /// <summary>The replacement produced an identical document — nothing changed.</summary>
        internal bool NoOp { get; }

        /// <summary>
        /// The edit was refused: <see cref="WorkflowDocument.Create"/>
        /// rejected the data and the session keeps its current document.
        /// </summary>
        internal bool Rejected => !Applied && !NoOp;

        /// <summary>The refusal diagnostics on a rejected edit; empty otherwise.</summary>
        internal IReadOnlyList<Diagnostic> Diagnostics { get; }

        /// <summary>The session's document after the call — the adopted replacement, or the unchanged current on NoOp/rejection.</summary>
        internal WorkflowDocument Document { get; }
    }

    /// <summary>
    /// An immutable <see cref="WorkflowDocument"/> edit session: the
    /// document a surface edits, the baseline it last synced against the
    /// JSON source of truth and the revision that baseline was observed
    /// at (SPEC §0.6 SG-17, §H7 item 3). Edits never mutate a document —
    /// a controlled replacement composes explicit
    /// <see cref="WorkflowDocumentData"/> collections, produces a new
    /// immutable document through <see cref="WorkflowDocument.Create"/>,
    /// or returns the create's diagnostics with the session untouched.
    /// Non-owned metadata (<c>title</c>, <c>description</c>,
    /// <c>tags</c>, <c>x-*</c>) rides the document — never silently
    /// dropped — and <see cref="PrepareOutput"/> carries it
    /// byte-exactly into the publishable text.
    /// </summary>
    /// <remarks>
    /// The session owns the owned-keys view only: the seven
    /// members the SPEC §0.6 SG-17 graft owns
    /// (nodes/controlEdges/dataEdges/inputs/inputBindings/outputs/layout)
    /// plus the document's own non-owned members. It performs no disk
    /// I/O itself beyond the injected
    /// <see cref="WorkflowDocumentFile.DiskRead"/> a caller hands to
    /// <see cref="Load"/>; writes stay the caller's
    /// coordinator-mediated publish.
    /// </remarks>
    internal sealed class WorkflowDocumentSession
    {
        private WorkflowDocument _document;
        private WorkflowDocument? _baseline;
        private string? _baselineBytesHash;
        private bool _validationStale;

        private WorkflowDocumentSession(
            WorkflowDocument document,
            WorkflowDocument? baseline,
            string? baselineBytesHash,
            bool validationStale)
        {
            _document = document;
            _baseline = baseline;
            _baselineBytesHash = baselineBytesHash;
            _validationStale = validationStale;
        }

        /// <summary>
        /// Opens a session over <paramref name="document"/> with no
        /// linked baseline — a new document that has never been synced:
        /// <see cref="IsLinked"/> is false and <see cref="IsDirty"/> is
        /// true until the first <see cref="MarkSynced"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static WorkflowDocumentSession Create(WorkflowDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            return new WorkflowDocumentSession(document, null, null, validationStale: true);
        }

        /// <summary>
        /// Opens a session already synced to <paramref name="document"/>:
        /// the baseline and the current document are the same immutable
        /// instance, so the session starts clean.
        /// <paramref name="syncedBytesHash"/> is the lowercase-hex SHA-256
        /// of the exact on-disk bytes the sync was made against — null
        /// when the link is to a document rather than to observed bytes.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static WorkflowDocumentSession Link(
            WorkflowDocument document, string? syncedBytesHash = null)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            return new WorkflowDocumentSession(
                document, document, syncedBytesHash, validationStale: false);
        }

        /// <summary>
        /// Opens a session from a disk read: the parsed document becomes
        /// both the current document and the baseline, and
        /// <see cref="BaselineBytesHash"/> is the read's byte revision —
        /// the consent a later bound publish re-proves (SPEC §H7 item 3).
        /// Null when the read is absent, unreadable or unparseable — the
        /// caller's <see cref="WorkflowDocumentFile.DiskRead"/> carries
        /// the detail.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="disk"/> is null.</exception>
        internal static WorkflowDocumentSession? Load(WorkflowDocumentFile.DiskRead disk)
        {
            if (disk is null)
            {
                throw new ArgumentNullException(nameof(disk));
            }
            var document = disk.ParsedDocument;
            return document is null
                ? null
                : new WorkflowDocumentSession(
                    document, document, disk.BytesHash, validationStale: false);
        }

        /// <summary>The session's current immutable document.</summary>
        internal WorkflowDocument Document => _document;

        /// <summary>The baseline the session last synced with — null while unlinked.</summary>
        internal WorkflowDocument? Baseline => _baseline;

        /// <summary>
        /// The lowercase-hex SHA-256 of the exact bytes the baseline was
        /// observed at; null when the link never recorded bytes.
        /// </summary>
        internal string? BaselineBytesHash => _baselineBytesHash;

        /// <summary>A baseline exists — the session is synced to the JSON source of truth.</summary>
        internal bool IsLinked => _baseline is not null;

        /// <summary>
        /// The current document differs from the baseline (or no baseline
        /// exists): content the JSON source of truth does not yet carry.
        /// The comparison is the full §A3 write — a document that differs
        /// only in non-owned metadata is still a changed document.
        /// </summary>
        internal bool IsDirty =>
            _baseline is null ||
            !string.Equals(
                WorkflowSerializer.Write(_document),
                WorkflowSerializer.Write(_baseline),
                StringComparison.Ordinal);

        /// <summary>
        /// The owned-content revision of the current document — the
        /// {canonical, layout} projection hash the §H7 item 3 sync checks
        /// compare against.
        /// </summary>
        internal string GuiOwnedHash => WorkflowDocumentFile.GuiOwnedHash(_document);

        /// <summary>
        /// An edit made the current document stale for the §D validation
        /// pass — cleared by <see cref="MarkValidated"/>. Starts true on
        /// a <see cref="Create"/>d session and on any adopted edit.
        /// </summary>
        internal bool ValidationStale => _validationStale;

        /// <summary>
        /// The controlled edit: <paramref name="data"/> composes the full
        /// replacement document through explicit
        /// <see cref="WorkflowDocumentData"/> collections — typically
        /// built from <see cref="ToData"/> of the current document so
        /// unknown <c>x-*</c> and non-owned members survive untouched.
        /// The new immutable document is adopted only when
        /// <see cref="WorkflowDocument.Create"/> accepts it; a rejection
        /// returns the create diagnostics and leaves the session
        /// untouched. An identical replacement is a no-op — the session
        /// keeps its current instance and reports no change.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        internal DocumentEditResult ApplyReplacement(WorkflowDocumentData data)
        {
            if (data is null)
            {
                throw new ArgumentNullException(nameof(data));
            }
            var created = WorkflowDocument.Create(data);
            if (!created.Ok || created.Value is null)
            {
                return new DocumentEditResult(
                    applied: false, noOp: false, created.Diagnostics, _document);
            }
            var next = created.Value;
            if (string.Equals(
                WorkflowSerializer.Write(next),
                WorkflowSerializer.Write(_document),
                StringComparison.Ordinal))
            {
                return new DocumentEditResult(
                    applied: false, noOp: true, null, _document);
            }
            _document = next;
            _validationStale = true;
            return new DocumentEditResult(
                applied: true, noOp: false, created.Diagnostics, _document);
        }

        /// <summary>
        /// Records that the §D validation pass saw the current document —
        /// clears <see cref="ValidationStale"/> until the next adopted
        /// edit.
        /// </summary>
        internal void MarkValidated() => _validationStale = false;

        /// <summary>
        /// Moves the sync baseline to the current document — the state
        /// after a successful publish or reload.
        /// <paramref name="bytesHash"/> is the lowercase-hex SHA-256 of
        /// the exact bytes the sync was made against; when null the hash
        /// of the canonical write of the document stands in — the
        /// byte-exact idempotency signal only fires when the real bytes
        /// were recorded.
        /// </summary>
        internal void MarkSynced(string? bytesHash = null)
        {
            _baseline = _document;
            _baselineBytesHash = bytesHash ??
                JsonSaveCoordinator.Sha256Hex(
                    new UTF8Encoding(false).GetBytes(
                        WorkflowSerializer.Write(_document)));
        }

        /// <summary>
        /// The publishable output for the current document: the §A3
        /// writer's text with the non-owned members carried byte-exactly
        /// from <paramref name="carryText"/> — the text the file was last
        /// read at (SPEC §0.6 SG-17, §H7 item 3). Pass null to emit the
        /// document without a carry source.
        /// </summary>
        internal WorkflowDocumentFile.Output PrepareOutput(string? carryText) =>
            WorkflowDocumentFile.BuildOutput(_document, carryText);

        /// <summary>
        /// The explicit <see cref="WorkflowDocumentData"/> projection of
        /// <paramref name="document"/> — every owned collection plus the
        /// non-owned members (<c>title</c>, <c>description</c>,
        /// <c>tags</c>, <c>x-*</c>, <c>schemaVersion</c>, <c>id</c>,
        /// <c>layout</c>) and every §A2 member-presence marker (OD-08), so
        /// an edit built on it never silently drops content the model
        /// carries and a presence distinction survives a session
        /// round-trip.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="document"/> is null.</exception>
        internal static WorkflowDocumentData ToData(WorkflowDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            var nodes = new List<NodeData>(document.Nodes.Count);
            foreach (var node in document.Nodes)
            {
                nodes.Add(new NodeData
                {
                    Id = node.Id,
                    Operation = node.Operation,
                    Version = node.Version,
                    Parameters = node.Parameters.Count == 0 &&
                        node.ParametersPresence != MemberPresence.Present
                            ? null
                            : ToTokenMap(node.Parameters),
                    ParametersPresence = node.ParametersPresence,
                    Label = node.Label,
                    LabelPresence = node.LabelPresence,
                    Policy = node.Policy,
                });
            }
            return new WorkflowDocumentData
            {
                SchemaVersion = document.SchemaVersion,
                Id = document.Id,
                Title = document.Title,
                TitlePresence = document.TitlePresence,
                Description = document.Description,
                DescriptionPresence = document.DescriptionPresence,
                Tags = CopyOrNull(document.Tags, document.TagsPresence),
                TagsPresence = document.TagsPresence,
                Inputs = CopyOrNull(document.Inputs, document.InputsPresence),
                InputsPresence = document.InputsPresence,
                Outputs = CopyOrNull(document.Outputs, document.OutputsPresence),
                OutputsPresence = document.OutputsPresence,
                Nodes = nodes,
                ControlEdges = new List<ControlEdge>(document.ControlEdges),
                DataEdges = CopyOrNull(document.DataEdges, document.DataEdgesPresence),
                DataEdgesPresence = document.DataEdgesPresence,
                InputBindings = CopyOrNull(document.InputBindings, document.InputBindingsPresence),
                InputBindingsPresence = document.InputBindingsPresence,
                Layout = document.Layout,
                LayoutPresence = document.LayoutPresence,
                Extensions = document.Extensions.Count == 0
                    ? null
                    : ToTokenMap(document.Extensions),
            };
        }

        // The §A2 rule for an owned collection member: the explicit-empty
        // state survives only while the document actually carries it; the
        // JSON null state rides the marker alone (OD-08).
        private static List<T>? CopyOrNull<T>(IReadOnlyList<T> source, MemberPresence presence) =>
            source.Count == 0 && presence != MemberPresence.Present
                ? null
                : new List<T>(source);

        private static Dictionary<string, JToken> ToTokenMap(
            IReadOnlyDictionary<string, JsonValue> source)
        {
            var map = new Dictionary<string, JToken>(
                source.Count, StringComparer.Ordinal);
            foreach (var pair in source)
            {
                map[pair.Key] = pair.Value.ToToken();
            }
            return map;
        }
    }
}
