#nullable enable

// T-W5.3-21 — shared semantic workflow document diff service (SPEC §H7
// item 3, §A3, §A4, §A8, §0.6 SG-17; PERSIST-01). A read-only internal
// service classifies the semantic differences between two workflow
// documents — node, edge, input, output, layout, metadata, tag, extension,
// unknown-member and member-presence changes — in stable order with
// redacted machine-readable summaries, the shared foundation the conflict
// UI (T-W5.3-24) and the migration preview (T-W5.3-25) consume. It never
// writes, merges or resolves.
//
// The comparison runs on the strict SG-02 parse of the document text, not
// on WorkflowDocument: the model deliberately drops exactly the content
// this service must see — unknown non-"x-" members (OW-WF-006 warnings)
// and the lexical states the §A2 presence markers record. Semantic
// equivalence follows the §A4 normalization: absent, explicit-null and
// empty collection members collapse to one empty set, an omitted
// controlEdges[] fromPort means "next", an absent or null "policy" and
// the empty policy object are the same all-defaults state the Core model
// reads, and Canonical JSON decides value identity, so ordering
// noise, key order and equivalent number forms report no change.

using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;

namespace OpWeave.DocumentServices
{
    /// <summary>The semantic category one classified difference belongs to.</summary>
    internal enum DocumentChangeCategory
    {
        /// <summary>A change inside the workflow's <c>nodes</c> content.</summary>
        Node = 0,

        /// <summary>A change in <c>controlEdges</c>, <c>dataEdges</c> or <c>inputBindings</c> wiring.</summary>
        Edge = 1,

        /// <summary>A change inside <c>inputs</c>.</summary>
        Input = 2,

        /// <summary>A change inside <c>outputs</c>.</summary>
        Output = 3,

        /// <summary>A change inside <c>layout</c> — node positions and notes.</summary>
        Layout = 4,

        /// <summary>A change in <c>schemaVersion</c>, <c>id</c>, <c>title</c> or <c>description</c>.</summary>
        Metadata = 5,

        /// <summary>A change in <c>tags</c> membership.</summary>
        Tag = 6,

        /// <summary>A change in an <c>x-*</c> extension member.</summary>
        Extension = 7,

        /// <summary>
        /// A change in a property the §A2 schema does not know at its object
        /// position — the members the §A3 read reports as OW-WF-006 and the
        /// document model cannot hold.
        /// </summary>
        UnknownMember = 8,

        /// <summary>
        /// A lexical presence-state transition of a §A2 P2 optional member
        /// (absent / null / empty / nonEmpty) — persistence fidelity, never
        /// an execution-semantics change.
        /// </summary>
        MemberPresence = 9,
    }

    /// <summary>How one classified difference reads directionally (base → candidate).</summary>
    internal enum DocumentChangeKind
    {
        /// <summary>The candidate carries the element or member; the base did not.</summary>
        Added = 0,

        /// <summary>The base carried the element or member; the candidate does not.</summary>
        Removed = 1,

        /// <summary>Both sides carry it with different content or presence state.</summary>
        Changed = 2,
    }

    /// <summary>Whether one side of a comparison supplied a diffable document object.</summary>
    internal enum DocumentDiffSide
    {
        /// <summary>The side parsed as strict JSON and its root is an object.</summary>
        Parsed = 0,

        /// <summary>
        /// The side did not parse under the strict SG-02 reader, or its root
        /// is not an object — no member diff exists for it.
        /// </summary>
        Unreadable = 1,
    }

    /// <summary>The lexical presence state of one member (SPEC §A2 P2).</summary>
    internal enum DocumentPresenceState
    {
        /// <summary>The member was not written.</summary>
        Absent = 0,

        /// <summary>The member was written as the JSON literal <c>null</c>.</summary>
        Null = 1,

        /// <summary>The member was written as an empty <c>[]</c> or <c>{}</c>.</summary>
        Empty = 2,

        /// <summary>The member was written with a non-empty value.</summary>
        NonEmpty = 3,
    }

    /// <summary>One classified difference between the two compared documents.</summary>
    /// <remarks>
    /// <see cref="Path"/> is a stable JsonPath-shaped locator: object
    /// members join with "." and keyed collection elements name their
    /// identity ("$.nodes[build]", "$.controlEdges[a->b:next]"), never an
    /// array index, so reordering a document cannot change it.
    /// <see cref="From"/> and <see cref="To"/> carry the values as the
    /// credential mask (SPEC §F6) renders them; a null reference means the
    /// member did not exist on that side. For
    /// <see cref="DocumentChangeCategory.MemberPresence"/> entries both are
    /// string tokens naming the state ("absent", "null", "empty",
    /// "nonEmpty") — never document content.
    /// </remarks>
    internal sealed class DocumentChange
    {
        internal DocumentChange(
            DocumentChangeCategory category,
            DocumentChangeKind kind,
            string path,
            string? nodeId,
            JToken? from,
            JToken? to)
        {
            Category = category;
            Kind = kind;
            Path = path;
            NodeId = nodeId;
            From = from;
            To = to;
        }

        internal DocumentChangeCategory Category { get; }

        internal DocumentChangeKind Kind { get; }

        /// <summary>The identity-stable locator of the changed member or element.</summary>
        internal string Path { get; }

        /// <summary>The node id this change is scoped to, when it lives inside a node's members or layout position.</summary>
        internal string? NodeId { get; }

        /// <summary>The masked value or presence state on the base side; null when the member did not exist there.</summary>
        internal JToken? From { get; }

        /// <summary>The masked value or presence state on the candidate side; null when the member does not exist there.</summary>
        internal JToken? To { get; }
    }

    /// <summary>The outcome of one <see cref="WorkflowDocumentDiff.Compare"/> call.</summary>
    internal sealed class DocumentDiffResult
    {
        internal DocumentDiffResult(
            DocumentDiffSide baseSide,
            DocumentDiffSide candidateSide,
            IReadOnlyList<DocumentChange> changes)
        {
            BaseSide = baseSide;
            CandidateSide = candidateSide;
            Changes = changes;
        }

        /// <summary>Whether the base side supplied a diffable document object.</summary>
        internal DocumentDiffSide BaseSide { get; }

        /// <summary>Whether the candidate side supplied a diffable document object.</summary>
        internal DocumentDiffSide CandidateSide { get; }

        /// <summary>True when both sides supplied a diffable document and <see cref="Changes"/> is the classification.</summary>
        internal bool Compared =>
            BaseSide == DocumentDiffSide.Parsed &&
            CandidateSide == DocumentDiffSide.Parsed;

        /// <summary>
        /// The classified differences in deterministic traversal order —
        /// the §A2 top-level member order, keyed elements and member maps in
        /// ordinal key order. Empty when the documents are equivalent or the
        /// sides were not compared.
        /// </summary>
        internal IReadOnlyList<DocumentChange> Changes { get; }

        /// <summary>
        /// The machine-readable redacted summary as canonical JSON text —
        /// byte-identical for identical input on every run and host: side
        /// states, the compared flag and every change's category, kind,
        /// path, optional nodeId and masked values.
        /// </summary>
        internal string ToSummaryJson()
        {
            var changes = new JArray();
            foreach (var change in Changes)
            {
                var item = new JObject
                {
                    ["category"] = new JValue(WorkflowDocumentDiff.CategoryName(change.Category)),
                    ["kind"] = new JValue(WorkflowDocumentDiff.KindName(change.Kind)),
                    ["path"] = new JValue(CredentialMask.MaskText(change.Path)),
                };
                var nodeId = change.NodeId;
                if (nodeId is not null)
                {
                    item["nodeId"] = new JValue(CredentialMask.MaskText(nodeId));
                }
                if (change.From is not null)
                {
                    item["from"] = change.From;
                }
                if (change.To is not null)
                {
                    item["to"] = change.To;
                }
                changes.Add(item);
            }
            return CanonicalJson.Serialize(new JObject
            {
                ["base"] = new JValue(WorkflowDocumentDiff.SideName(BaseSide)),
                ["candidate"] = new JValue(WorkflowDocumentDiff.SideName(CandidateSide)),
                ["changes"] = changes,
                ["compared"] = new JValue(Compared),
            });
        }
    }

    /// <summary>
    /// The read-only semantic diff of two workflow documents (T-W5.3-21;
    /// SPEC §H7 item 3, §A3, §A4, §A8, §0.6 SG-17).
    /// </summary>
    /// <remarks>
    /// Both overloads accept the strict SG-02 document form: the text
    /// overload parses each side with <see cref="CanonicalJson.Parse"/>, so
    /// comments, duplicate keys and every grammar violation mark that side
    /// <see cref="DocumentDiffSide.Unreadable"/> — never a thrown parse
    /// error — and a root that is not an object is unreadable the same way.
    /// The token overload diffs tokens that already hold the JSON value
    /// model; a non-object token is unreadable and values outside the
    /// canonical value model fail <see cref="CanonicalJson.Serialize"/>
    /// exactly as they fail every other canonical consumer.
    /// </remarks>
    internal static class WorkflowDocumentDiff
    {
        private static readonly JArray s_noElements = new JArray();

        private static readonly JObject s_noMembers = new JObject();

        // The §A2 schema's member set at the document root: everything a
        // non-"x-" root property falls outside of is an unknown member.
        private static readonly HashSet<string> s_rootMembers = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "schemaVersion", "id", "title", "description", "tags",
            "inputs", "outputs", "nodes", "controlEdges", "dataEdges",
            "inputBindings", "layout",
        };

        private static readonly HashSet<string> s_nodeMembers = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "id", "operation", "version", "parameters", "label", "policy",
        };

        private static readonly HashSet<string> s_policyMembers = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "timeoutSeconds", "maxAttempts",
        };

        private static readonly HashSet<string> s_inputMembers = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "id", "type", "required", "default", "description",
        };

        private static readonly HashSet<string> s_outputMembers = new HashSet<string>(
            StringComparer.Ordinal)
        {
            "id", "from", "description",
        };

        private static readonly HashSet<string> s_controlEdgeMembers =
            new HashSet<string>(StringComparer.Ordinal) { "from", "to", "fromPort" };

        private static readonly HashSet<string> s_dataEdgeMembers =
            new HashSet<string>(StringComparer.Ordinal) { "from", "to" };

        private static readonly HashSet<string> s_inputBindingMembers =
            new HashSet<string>(StringComparer.Ordinal) { "fromInput", "to" };

        private static readonly HashSet<string> s_portRefMembers =
            new HashSet<string>(StringComparer.Ordinal) { "node", "port" };

        private static readonly HashSet<string> s_layoutMembers =
            new HashSet<string>(StringComparer.Ordinal) { "nodes", "notes" };

        private static readonly HashSet<string> s_positionMembers =
            new HashSet<string>(StringComparer.Ordinal) { "x", "y" };

        private static readonly HashSet<string> s_noteMembers =
            new HashSet<string>(StringComparer.Ordinal) { "id", "x", "y", "text" };

        // The matched-element member diff signature: both elements share a
        // collection key at <paramref name="path"/>; <paramref name="nodeId"/>
        // is the owning node id when the element lives inside one, and
        // <paramref name="memberKey"/> is the key the element was matched
        // under — the masking context a keyed value needs (a parameter
        // named "password" renders "***", never its value).
        private delegate void ElementDiff(
            List<DocumentChange> changes,
            JToken baseElement,
            JToken candidateElement,
            string path,
            string? nodeId,
            string memberKey);

        /// <summary>
        /// Classifies the semantic differences between the workflow
        /// documents two strict-JSON texts carry (base → candidate).
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static DocumentDiffResult Compare(string baseText, string candidateText)
        {
            if (baseText is null)
            {
                throw new ArgumentNullException(nameof(baseText));
            }
            if (candidateText is null)
            {
                throw new ArgumentNullException(nameof(candidateText));
            }
            return CompareObjects(
                RootObject(CanonicalJson.Parse(baseText)),
                RootObject(CanonicalJson.Parse(candidateText)));
        }

        /// <summary>
        /// Classifies the semantic differences between two tokens that
        /// already hold the JSON value model — migration input/output
        /// objects included (base → candidate).
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static DocumentDiffResult Compare(JToken baseDocument, JToken candidateDocument)
        {
            if (baseDocument is null)
            {
                throw new ArgumentNullException(nameof(baseDocument));
            }
            if (candidateDocument is null)
            {
                throw new ArgumentNullException(nameof(candidateDocument));
            }
            return CompareObjects(baseDocument as JObject, candidateDocument as JObject);
        }

        /// <summary>
        /// Classifies the semantic differences between two parsed documents
        /// through their §A3 serialized form (base → candidate). Unknown
        /// members the model could not hold are not part of this input —
        /// text-level callers keep them by comparing the texts themselves.
        /// </summary>
        /// <exception cref="ArgumentNullException">An argument is null.</exception>
        internal static DocumentDiffResult Compare(
            WorkflowDocument baseline, WorkflowDocument candidate)
        {
            if (baseline is null)
            {
                throw new ArgumentNullException(nameof(baseline));
            }
            if (candidate is null)
            {
                throw new ArgumentNullException(nameof(candidate));
            }
            return Compare(
                WorkflowSerializer.Write(baseline), WorkflowSerializer.Write(candidate));
        }

        /// <summary>The machine-readable name of <paramref name="category"/>.</summary>
        internal static string CategoryName(DocumentChangeCategory category) =>
            category switch
            {
                DocumentChangeCategory.Node => "node",
                DocumentChangeCategory.Edge => "edge",
                DocumentChangeCategory.Input => "input",
                DocumentChangeCategory.Output => "output",
                DocumentChangeCategory.Layout => "layout",
                DocumentChangeCategory.Metadata => "metadata",
                DocumentChangeCategory.Tag => "tag",
                DocumentChangeCategory.Extension => "extension",
                DocumentChangeCategory.UnknownMember => "unknownMember",
                DocumentChangeCategory.MemberPresence => "memberPresence",
                _ => throw new ArgumentOutOfRangeException(nameof(category)),
            };

        /// <summary>The machine-readable name of <paramref name="kind"/>.</summary>
        internal static string KindName(DocumentChangeKind kind) =>
            kind switch
            {
                DocumentChangeKind.Added => "added",
                DocumentChangeKind.Removed => "removed",
                DocumentChangeKind.Changed => "changed",
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };

        /// <summary>The machine-readable name of one side's parse state.</summary>
        internal static string SideName(DocumentDiffSide side) =>
            side switch
            {
                DocumentDiffSide.Parsed => "parsed",
                DocumentDiffSide.Unreadable => "unreadable",
                _ => throw new ArgumentOutOfRangeException(nameof(side)),
            };

        /// <summary>The machine-readable name of one member's lexical presence state.</summary>
        internal static string PresenceName(DocumentPresenceState state) =>
            state switch
            {
                DocumentPresenceState.Absent => "absent",
                DocumentPresenceState.Null => "null",
                DocumentPresenceState.Empty => "empty",
                DocumentPresenceState.NonEmpty => "nonEmpty",
                _ => throw new ArgumentOutOfRangeException(nameof(state)),
            };

        // ── Entry points ────────────────────────────────────────────────

        private static JObject? RootObject(Result<JToken> parsed) =>
            parsed.Ok && parsed.Value is JObject obj ? obj : null;

        private static DocumentDiffResult CompareObjects(JObject? baseline, JObject? candidate)
        {
            var baseSide = baseline is null ? DocumentDiffSide.Unreadable : DocumentDiffSide.Parsed;
            var candidateSide =
                candidate is null ? DocumentDiffSide.Unreadable : DocumentDiffSide.Parsed;
            IReadOnlyList<DocumentChange> changes =
                baseline is not null && candidate is not null
                    ? DiffRoot(baseline, candidate)
                    : Array.Empty<DocumentChange>();
            return new DocumentDiffResult(baseSide, candidateSide, changes);
        }

        // ── Root member traversal (SPEC §A2 write order) ────────────────

        private static List<DocumentChange> DiffRoot(JObject baseline, JObject candidate)
        {
            var changes = new List<DocumentChange>();
            DiffScalar(changes, baseline, candidate, "schemaVersion",
                "$.schemaVersion", DocumentChangeCategory.Metadata, null, tracked: false);
            DiffScalar(changes, baseline, candidate, "id",
                "$.id", DocumentChangeCategory.Metadata, null, tracked: false);
            DiffScalar(changes, baseline, candidate, "title",
                "$.title", DocumentChangeCategory.Metadata, null, tracked: true);
            DiffScalar(changes, baseline, candidate, "description",
                "$.description", DocumentChangeCategory.Metadata, null, tracked: true);
            DiffTags(changes, baseline, candidate);
            DiffInputs(changes, baseline, candidate);
            DiffOutputs(changes, baseline, candidate);
            DiffNodes(changes, baseline, candidate);
            DiffEdges(changes, baseline, candidate, "controlEdges", "$.controlEdges",
                tracked: false, ControlEdgeKey, ControlEdgeLabel, DiffControlEdge);
            DiffEdges(changes, baseline, candidate, "dataEdges", "$.dataEdges",
                tracked: true, DataEdgeKey, DataEdgeLabel, DiffDataEdge);
            DiffEdges(changes, baseline, candidate, "inputBindings", "$.inputBindings",
                tracked: true, InputBindingKey, InputBindingLabel, DiffInputBinding);
            DiffLayout(changes, baseline, candidate);
            DiffNamedMembers(
                changes, baseline, candidate,
                key => key.StartsWith("x-", StringComparison.Ordinal),
                "$.", DocumentChangeCategory.Extension);
            DiffNamedMembers(
                changes, baseline, candidate,
                key => !s_rootMembers.Contains(key) &&
                    !key.StartsWith("x-", StringComparison.Ordinal),
                "$.", DocumentChangeCategory.UnknownMember);
            return changes;
        }

        // ── Member primitives ───────────────────────────────────────────

        // A named scalar member: a tracked member emits its presence
        // transition first, and its content compare then collapses absent
        // and explicit-null to the same no-value — the states the presence
        // entry already reports. Untracked members compare raw, so absent
        // and explicit null stay distinct content states of the member.
        private static void DiffScalar(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string name,
            string path,
            DocumentChangeCategory category,
            string? nodeId,
            bool tracked)
        {
            if (tracked)
            {
                DiffPresence(changes, a, b, name, path, nodeId);
            }
            var pa = a.Property(name);
            var pb = b.Property(name);
            var va = tracked ? ScalarContent(pa) : RawValue(pa);
            var vb = tracked ? ScalarContent(pb) : RawValue(pb);
            if (!ValueEqual(va, vb))
            {
                changes.Add(new DocumentChange(
                    category, DocumentChangeKind.Changed, path, nodeId,
                    Masked(name, va), Masked(name, vb)));
            }
        }

        private static void DiffPresence(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string name,
            string path,
            string? nodeId)
        {
            var sa = PresenceOf(a.Property(name));
            var sb = PresenceOf(b.Property(name));
            if (sa != sb)
            {
                changes.Add(new DocumentChange(
                    DocumentChangeCategory.MemberPresence, DocumentChangeKind.Changed,
                    path, nodeId,
                    new JValue(PresenceName(sa)), new JValue(PresenceName(sb))));
            }
        }

        // Every member of the object pair the predicate selects, compared
        // name-wise in ordinal order — the extension and unknown-member
        // passes of the root and of each nested object position.
        private static void DiffNamedMembers(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            Func<string, bool> select,
            string pathPrefix,
            DocumentChangeCategory category,
            string? nodeId = null)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var property in a.Properties())
            {
                if (select(property.Name))
                {
                    names.Add(property.Name);
                }
            }
            foreach (var property in b.Properties())
            {
                if (select(property.Name))
                {
                    names.Add(property.Name);
                }
            }
            foreach (var name in names)
            {
                var pa = a.Property(name);
                var pb = b.Property(name);
                var path = pathPrefix + name;
                if (pa is null)
                {
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Added, path, nodeId,
                        null, Masked(name, pb!.Value)));
                }
                else if (pb is null)
                {
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Removed, path, nodeId,
                        Masked(name, pa.Value), null));
                }
                else if (!ValueEqual(pa.Value, pb.Value))
                {
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Changed, path, nodeId,
                        Masked(name, pa.Value), Masked(name, pb.Value)));
                }
            }
        }

        // The unknown-member pass over one schema object position: every
        // member outside the known set, name-wise in ordinal order.
        private static void DiffUnknownMembers(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string path,
            string? nodeId,
            HashSet<string> known)
        {
            DiffNamedMembers(
                changes, a, b, key => !known.Contains(key), path + ".",
                DocumentChangeCategory.UnknownMember, nodeId);
        }

        // ── Collection primitives ───────────────────────────────────────

        // The element view of a collection member: an array carries its
        // elements, absent and explicit-null carry the §A4-equivalent empty
        // set, and anything else is a kind-mismatch the caller reports as a
        // whole-member change.
        private static JArray? ElementsOf(JProperty? member)
        {
            if (member is null || member.Value.Type == JTokenType.Null)
            {
                return s_noElements;
            }
            return member.Value as JArray;
        }

        // The object view of a container member under the same reading.
        private static JObject? MembersOf(JProperty? member)
        {
            if (member is null || member.Value.Type == JTokenType.Null)
            {
                return s_noMembers;
            }
            return member.Value as JObject;
        }

        // A whole-member fallback for a member whose token is neither an
        // absent/null collection nor the expected container kind.
        private static void DiffWholeMember(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string name,
            string path,
            DocumentChangeCategory category,
            string? nodeId)
        {
            var va = a.Property(name)?.Value;
            var vb = b.Property(name)?.Value;
            if (!ValueEqual(va, vb))
            {
                changes.Add(new DocumentChange(
                    category, DocumentChangeKind.Changed, path, nodeId,
                    Masked(name, va), Masked(name, vb)));
            }
        }

        // The keyed-set diff shared by every identity-keyed collection:
        // elements are grouped by their identity key (occurrences paired in
        // canonical order), paired elements get the element member diff,
        // unpaired ones are additions and removals. Element order inside
        // the arrays is never significant.
        private static void DiffKeyed(
            List<DocumentChange> changes,
            JArray a,
            JArray b,
            string path,
            DocumentChangeCategory category,
            Func<JToken, string> keyOf,
            Func<JToken, string> labelOf,
            Func<JToken, string?>? nodeIdOf,
            ElementDiff? matched)
        {
            var groupedA = GroupBy(a, keyOf);
            var groupedB = GroupBy(b, keyOf);
            var keys = new SortedSet<string>(groupedA.Keys, StringComparer.Ordinal);
            keys.UnionWith(groupedB.Keys);
            foreach (var key in keys)
            {
                var la = groupedA.TryGetValue(key, out var listA)
                    ? listA
                    : (IReadOnlyList<JToken>)Array.Empty<JToken>();
                var lb = groupedB.TryGetValue(key, out var listB)
                    ? listB
                    : (IReadOnlyList<JToken>)Array.Empty<JToken>();
                var paired = Math.Min(la.Count, lb.Count);
                for (var i = 0; i < la.Count; i++)
                {
                    var nodeId = nodeIdOf?.Invoke(la[i]);
                    var label = ElementLabel(path, labelOf(la[i]), i, la.Count);
                    if (i < paired)
                    {
                        matched?.Invoke(changes, la[i], lb[i], label, nodeId, key);
                    }
                    else
                    {
                        changes.Add(new DocumentChange(
                            category, DocumentChangeKind.Removed, label, nodeId,
                            CredentialMask.MaskToken(la[i]), null));
                    }
                }
                for (var i = paired; i < lb.Count; i++)
                {
                    var nodeId = nodeIdOf?.Invoke(lb[i]);
                    var label = ElementLabel(path, labelOf(lb[i]), i, lb.Count);
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Added, label, nodeId,
                        null, CredentialMask.MaskToken(lb[i])));
                }
            }
        }

        private static SortedDictionary<string, List<JToken>> GroupBy(
            JArray array, Func<JToken, string> keyOf)
        {
            var groups = new SortedDictionary<string, List<JToken>>(StringComparer.Ordinal);
            foreach (var element in array)
            {
                var key = keyOf(element);
                if (!groups.TryGetValue(key, out var list))
                {
                    groups[key] = list = new List<JToken>();
                }
                list.Add(element);
            }
            foreach (var list in groups.Values)
            {
                list.Sort(CompareCanonical);
            }
            return groups;
        }

        private static int CompareCanonical(JToken a, JToken b) =>
            string.CompareOrdinal(CanonicalJson.Serialize(a), CanonicalJson.Serialize(b));

        private static string ElementLabel(string path, string key, int occurrence, int total) =>
            path + "[" + (total > 1
                ? key + "#" + (occurrence + 1).ToString(CultureInfo.InvariantCulture)
                : key) + "]";

        // A keyed-object member diff — the value-map form of the keyed-set
        // diff, for parameters dictionaries and layout positions.
        // <paramref name="nodeIdOf"/> maps the member key to the node id the
        // change is scoped to (a layout position's key is the node id; a
        // parameters key resolves to the owning node).
        private static void DiffKeyedMap(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string path,
            DocumentChangeCategory category,
            Func<string, string?>? nodeIdOf,
            ElementDiff? matched)
        {
            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var property in a.Properties())
            {
                keys.Add(property.Name);
            }
            foreach (var property in b.Properties())
            {
                keys.Add(property.Name);
            }
            foreach (var key in keys)
            {
                var pa = a.Property(key);
                var pb = b.Property(key);
                var label = path + "[" + key + "]";
                var nodeId = nodeIdOf?.Invoke(key);
                if (pa is null)
                {
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Added, label, nodeId,
                        null, Masked(key, pb!.Value)));
                }
                else if (pb is null)
                {
                    changes.Add(new DocumentChange(
                        category, DocumentChangeKind.Removed, label, nodeId,
                        Masked(key, pa.Value), null));
                }
                else
                {
                    matched?.Invoke(changes, pa.Value, pb.Value, label, nodeId, key);
                }
            }
        }

        // ── Members with bespoke diffs ──────────────────────────────────

        private static void DiffTags(List<DocumentChange> changes, JObject a, JObject b)
        {
            DiffPresence(changes, a, b, "tags", "$.tags", null);
            var ea = ElementsOf(a.Property("tags"));
            var eb = ElementsOf(b.Property("tags"));
            if (ea is not null && eb is not null)
            {
                // Tag order is not semantic; the multiset compare keys each
                // element by its canonical text.
                DiffKeyed(
                    changes, ea, eb, "$.tags", DocumentChangeCategory.Tag,
                    CanonicalText, MaskedText, null, null);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "tags", "$.tags", DocumentChangeCategory.Tag, null);
            }
        }

        private static void DiffInputs(List<DocumentChange> changes, JObject a, JObject b)
        {
            DiffPresence(changes, a, b, "inputs", "$.inputs", null);
            var ea = ElementsOf(a.Property("inputs"));
            var eb = ElementsOf(b.Property("inputs"));
            if (ea is not null && eb is not null)
            {
                DiffKeyed(
                    changes, ea, eb, "$.inputs", DocumentChangeCategory.Input,
                    IdKey, IdLabel, null, DiffInputElement);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "inputs", "$.inputs", DocumentChangeCategory.Input, null);
            }
        }

        private static void DiffInputElement(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is not JObject oa || b is not JObject ob)
            {
                return;
            }
            DiffScalar(changes, oa, ob, "type", path + ".type",
                DocumentChangeCategory.Input, null, tracked: false);
            DiffScalar(changes, oa, ob, "required", path + ".required",
                DocumentChangeCategory.Input, null, tracked: false);
            DiffScalar(changes, oa, ob, "default", path + ".default",
                DocumentChangeCategory.Input, null, tracked: false);
            DiffScalar(changes, oa, ob, "description", path + ".description",
                DocumentChangeCategory.Input, null, tracked: true);
            DiffUnknownMembers(changes, oa, ob, path, null, s_inputMembers);
        }

        private static void DiffOutputs(List<DocumentChange> changes, JObject a, JObject b)
        {
            DiffPresence(changes, a, b, "outputs", "$.outputs", null);
            var ea = ElementsOf(a.Property("outputs"));
            var eb = ElementsOf(b.Property("outputs"));
            if (ea is not null && eb is not null)
            {
                DiffKeyed(
                    changes, ea, eb, "$.outputs", DocumentChangeCategory.Output,
                    IdKey, IdLabel, null, DiffOutputElement);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "outputs", "$.outputs", DocumentChangeCategory.Output, null);
            }
        }

        private static void DiffOutputElement(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is not JObject oa || b is not JObject ob)
            {
                return;
            }
            DiffScalar(changes, oa, ob, "from", path + ".from",
                DocumentChangeCategory.Output, null, tracked: false);
            DiffScalar(changes, oa, ob, "description", path + ".description",
                DocumentChangeCategory.Output, null, tracked: true);
            DiffUnknownMembers(changes, oa, ob, path, null, s_outputMembers);
        }

        private static void DiffNodes(List<DocumentChange> changes, JObject a, JObject b)
        {
            var ea = ElementsOf(a.Property("nodes"));
            var eb = ElementsOf(b.Property("nodes"));
            if (ea is not null && eb is not null)
            {
                DiffKeyed(
                    changes, ea, eb, "$.nodes", DocumentChangeCategory.Node,
                    IdKey, IdLabel, NodeIdOf, DiffNodeElement);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "nodes", "$.nodes", DocumentChangeCategory.Node, null);
            }
        }

        private static void DiffNodeElement(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is not JObject oa || b is not JObject ob)
            {
                return;
            }
            DiffScalar(changes, oa, ob, "operation", path + ".operation",
                DocumentChangeCategory.Node, nodeId, tracked: false);
            DiffScalar(changes, oa, ob, "version", path + ".version",
                DocumentChangeCategory.Node, nodeId, tracked: false);
            DiffParameters(changes, oa, ob, path, nodeId);
            DiffScalar(changes, oa, ob, "label", path + ".label",
                DocumentChangeCategory.Node, nodeId, tracked: true);
            DiffPolicy(changes, oa, ob, path, nodeId);
            DiffUnknownMembers(changes, oa, ob, path, nodeId, s_nodeMembers);
        }

        private static void DiffParameters(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string path,
            string? nodeId)
        {
            DiffPresence(changes, a, b, "parameters", path + ".parameters", nodeId);
            var pa = MembersOf(a.Property("parameters"));
            var pb = MembersOf(b.Property("parameters"));
            if (pa is not null && pb is not null)
            {
                DiffKeyedMap(
                    changes, pa, pb, path + ".parameters",
                    DocumentChangeCategory.Node, _ => nodeId, DiffParameterValue);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "parameters", path + ".parameters",
                    DocumentChangeCategory.Node, nodeId);
            }
        }

        private static void DiffParameterValue(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (!ValueEqual(a, b))
            {
                changes.Add(new DocumentChange(
                    DocumentChangeCategory.Node, DocumentChangeKind.Changed, path, nodeId,
                    Masked(memberKey, a), Masked(memberKey, b)));
            }
        }

        private static void DiffPolicy(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string path,
            string? nodeId)
        {
            // "policy": null collapses like the Core model's read, and §A4
            // makes no-policy — member absent or null — and the empty
            // policy object the same all-defaults state: the object view
            // reads no-policy as the empty member set, so a JObject on the
            // other side diffs member-wise against it. Only a token that
            // is no policy object at all falls back to the whole-member
            // change.
            var oa = MembersOf(a.Property("policy"));
            var ob = MembersOf(b.Property("policy"));
            if (oa is not null && ob is not null)
            {
                DiffScalar(changes, oa, ob, "timeoutSeconds",
                    path + ".policy.timeoutSeconds",
                    DocumentChangeCategory.Node, nodeId, tracked: true);
                DiffScalar(changes, oa, ob, "maxAttempts",
                    path + ".policy.maxAttempts",
                    DocumentChangeCategory.Node, nodeId, tracked: true);
                DiffUnknownMembers(
                    changes, oa, ob, path + ".policy", nodeId, s_policyMembers);
            }
            else
            {
                DiffWholeMember(
                    changes, a, b, "policy", path + ".policy",
                    DocumentChangeCategory.Node, nodeId);
            }
        }

        private static void DiffEdges(
            List<DocumentChange> changes,
            JObject a,
            JObject b,
            string name,
            string path,
            bool tracked,
            Func<JToken, string> keyOf,
            Func<JToken, string> labelOf,
            ElementDiff matched)
        {
            if (tracked)
            {
                DiffPresence(changes, a, b, name, path, null);
            }
            var ea = ElementsOf(a.Property(name));
            var eb = ElementsOf(b.Property(name));
            if (ea is not null && eb is not null)
            {
                DiffKeyed(changes, ea, eb, path, DocumentChangeCategory.Edge,
                    keyOf, labelOf, null, matched);
            }
            else
            {
                DiffWholeMember(changes, a, b, name, path, DocumentChangeCategory.Edge, null);
            }
        }

        private static void DiffControlEdge(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is JObject oa && b is JObject ob)
            {
                DiffUnknownMembers(changes, oa, ob, path, null, s_controlEdgeMembers);
            }
        }

        private static void DiffDataEdge(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is JObject oa && b is JObject ob)
            {
                DiffUnknownMembers(changes, oa, ob, path, null, s_dataEdgeMembers);
                DiffPortRefUnknowns(changes, oa["from"], ob["from"], path + ".from");
                DiffPortRefUnknowns(changes, oa["to"], ob["to"], path + ".to");
            }
        }

        private static void DiffInputBinding(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is JObject oa && b is JObject ob)
            {
                DiffUnknownMembers(changes, oa, ob, path, null, s_inputBindingMembers);
                DiffPortRefUnknowns(changes, oa["to"], ob["to"], path + ".to");
            }
        }

        private static void DiffPortRefUnknowns(
            List<DocumentChange> changes,
            JToken? a,
            JToken? b,
            string path)
        {
            if (a is JObject oa && b is JObject ob)
            {
                DiffUnknownMembers(changes, oa, ob, path, null, s_portRefMembers);
            }
        }

        private static void DiffLayout(List<DocumentChange> changes, JObject a, JObject b)
        {
            DiffPresence(changes, a, b, "layout", "$.layout", null);
            var la = MembersOf(a.Property("layout"));
            var lb = MembersOf(b.Property("layout"));
            if (la is null || lb is null)
            {
                DiffWholeMember(
                    changes, a, b, "layout", "$.layout",
                    DocumentChangeCategory.Layout, null);
                return;
            }
            var nodesA = MembersOf(la.Property("nodes"));
            var nodesB = MembersOf(lb.Property("nodes"));
            if (nodesA is not null && nodesB is not null)
            {
                DiffKeyedMap(
                    changes, nodesA, nodesB, "$.layout.nodes",
                    DocumentChangeCategory.Layout, key => key, DiffPosition);
            }
            else
            {
                DiffWholeMember(
                    changes, la, lb, "nodes", "$.layout.nodes",
                    DocumentChangeCategory.Layout, null);
            }
            var notesA = ElementsOf(la.Property("notes"));
            var notesB = ElementsOf(lb.Property("notes"));
            if (notesA is not null && notesB is not null)
            {
                DiffKeyed(
                    changes, notesA, notesB, "$.layout.notes",
                    DocumentChangeCategory.Layout, IdKey, IdLabel, null, DiffNote);
            }
            else
            {
                DiffWholeMember(
                    changes, la, lb, "notes", "$.layout.notes",
                    DocumentChangeCategory.Layout, null);
            }
            DiffUnknownMembers(changes, la, lb, "$.layout", null, s_layoutMembers);
        }

        private static void DiffPosition(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is not JObject oa || b is not JObject ob)
            {
                return;
            }
            var pa = PositionContent(oa);
            var pb = PositionContent(ob);
            if (!ValueEqual(pa, pb))
            {
                changes.Add(new DocumentChange(
                    DocumentChangeCategory.Layout, DocumentChangeKind.Changed,
                    path, nodeId,
                    CredentialMask.MaskToken(pa), CredentialMask.MaskToken(pb)));
            }
            DiffUnknownMembers(changes, oa, ob, path, nodeId, s_positionMembers);
        }

        private static void DiffNote(
            List<DocumentChange> changes,
            JToken a,
            JToken b,
            string path,
            string? nodeId,
            string memberKey)
        {
            if (a is not JObject oa || b is not JObject ob)
            {
                return;
            }
            var na = NoteContent(oa);
            var nb = NoteContent(ob);
            if (!ValueEqual(na, nb))
            {
                changes.Add(new DocumentChange(
                    DocumentChangeCategory.Layout, DocumentChangeKind.Changed,
                    path, nodeId,
                    CredentialMask.MaskToken(na), CredentialMask.MaskToken(nb)));
            }
            DiffUnknownMembers(changes, oa, ob, path, nodeId, s_noteMembers);
        }

        // ── Identity and value helpers ──────────────────────────────────

        private static string CanonicalText(JToken token) => CanonicalJson.Serialize(token);

        // The display form of an element named by its content: keys group
        // on the raw text, but a label becomes the change path the dialog
        // and the summary show, so it is built from the masked element.
        private static string MaskedText(JToken token) =>
            CanonicalJson.Serialize(CredentialMask.MaskToken(token));

        private static string IdKey(JToken element) =>
            element is JObject obj && obj["id"] is JValue id &&
            id.Type == JTokenType.String
                ? (string)id.Value!
                : CanonicalJson.Serialize(element);

        private static string IdLabel(JToken element) =>
            NodeIdOf(element) ?? MaskedText(element);

        private static string? NodeIdOf(JToken element) =>
            element is JObject obj && obj["id"] is JValue id &&
            id.Type == JTokenType.String
                ? (string)id.Value!
                : null;

        private static string? StringMember(JObject obj, string name) =>
            obj[name] is JValue value && value.Type == JTokenType.String
                ? (string)value.Value!
                : null;

        // The control edge identity (SPEC §A4): an omitted fromPort is the
        // "next" port, so its explicit and omitted forms key identically.
        private static string ControlEdgeKey(JToken element)
        {
            if (element is not JObject obj)
            {
                return CanonicalJson.Serialize(element);
            }
            var fromPort = obj["fromPort"] ?? JValue.CreateString("next");
            return CanonicalJson.Serialize(new JObject
            {
                ["from"] = CloneOrNull(obj["from"]),
                ["fromPort"] = CloneOrNull(fromPort),
                ["to"] = CloneOrNull(obj["to"]),
            });
        }

        private static string ControlEdgeLabel(JToken element)
        {
            if (element is JObject obj &&
                StringMember(obj, "from") is { } from &&
                StringMember(obj, "to") is { } to)
            {
                var port = StringMember(obj, "fromPort");
                return port is null || string.Equals(port, "next", StringComparison.Ordinal)
                    ? from + "->" + to
                    : from + "->" + to + ":" + port;
            }
            return MaskedText(element);
        }

        private static string DataEdgeKey(JToken element)
        {
            if (element is not JObject obj)
            {
                return CanonicalJson.Serialize(element);
            }
            return CanonicalJson.Serialize(new JObject
            {
                ["from"] = PortRefKey(obj["from"]),
                ["to"] = PortRefKey(obj["to"]),
            });
        }

        private static string DataEdgeLabel(JToken element)
        {
            if (element is JObject obj &&
                PortRefLabel(obj["from"]) is { } from &&
                PortRefLabel(obj["to"]) is { } to)
            {
                return from + "->" + to;
            }
            return MaskedText(element);
        }

        private static string InputBindingKey(JToken element)
        {
            if (element is not JObject obj)
            {
                return CanonicalJson.Serialize(element);
            }
            return CanonicalJson.Serialize(new JObject
            {
                ["fromInput"] = CloneOrNull(obj["fromInput"]),
                ["to"] = PortRefKey(obj["to"]),
            });
        }

        private static string InputBindingLabel(JToken element)
        {
            if (element is JObject obj &&
                StringMember(obj, "fromInput") is { } input &&
                PortRefLabel(obj["to"]) is { } to)
            {
                return input + "->" + to;
            }
            return MaskedText(element);
        }

        private static JToken PortRefKey(JToken? token)
        {
            if (token is not JObject obj)
            {
                return CloneOrNull(token);
            }
            return new JObject
            {
                ["node"] = CloneOrNull(obj["node"]),
                ["port"] = CloneOrNull(obj["port"]),
            };
        }

        private static string? PortRefLabel(JToken? token)
        {
            if (token is JObject obj &&
                StringMember(obj, "node") is { } node &&
                StringMember(obj, "port") is { } port)
            {
                return node + "." + port;
            }
            return null;
        }

        private static JToken CloneOrNull(JToken? token) =>
            token?.DeepClone() ?? JValue.CreateNull();

        private static JObject PositionContent(JObject position) =>
            new JObject
            {
                ["x"] = CloneOrNull(position["x"]),
                ["y"] = CloneOrNull(position["y"]),
            };

        private static JObject NoteContent(JObject note) =>
            new JObject
            {
                ["x"] = CloneOrNull(note["x"]),
                ["y"] = CloneOrNull(note["y"]),
                ["text"] = CloneOrNull(note["text"]),
            };

        private static JToken? RawValue(JProperty? member) => member?.Value;

        // The content view of a tracked scalar: absent and explicit-null
        // are the same no-value — the presence entry already carries the
        // lexical distinction.
        private static JToken? ScalarContent(JProperty? member) =>
            member is null || member.Value.Type == JTokenType.Null ? null : member.Value;

        private static DocumentPresenceState PresenceOf(JProperty? member)
        {
            if (member is null)
            {
                return DocumentPresenceState.Absent;
            }
            var value = member.Value;
            if (value.Type == JTokenType.Null)
            {
                return DocumentPresenceState.Null;
            }
            if ((value is JObject obj && obj.Count == 0) ||
                (value is JArray array && array.Count == 0))
            {
                return DocumentPresenceState.Empty;
            }
            return DocumentPresenceState.NonEmpty;
        }

        private static bool ValueEqual(JToken? a, JToken? b)
        {
            if (ReferenceEquals(a, b) || (a is null && b is null))
            {
                return true;
            }
            if (a is null || b is null)
            {
                return false;
            }
            return string.Equals(
                CanonicalJson.Serialize(a), CanonicalJson.Serialize(b),
                StringComparison.Ordinal);
        }

        // The §F6 credential mask applied in the member's own key context:
        // a secret-keyed member's value collapses to "***", every other
        // value keeps its masked content — the mask alone decides what a
        // secret-bearing value is.
        private static JToken? Masked(string? key, JToken? token)
        {
            if (token is null)
            {
                return null;
            }
            if (key is null)
            {
                return CredentialMask.MaskToken(token);
            }
            var wrapped = (JObject)CredentialMask.MaskToken(
                new JObject { [key] = token.DeepClone() });
            return wrapped[key];
        }
    }
}
