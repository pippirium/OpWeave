#nullable enable

// T-W5.3-25 — graph-buffer proof for explicit migration Apply. Semantic export
// equality is necessary but not sufficient: the exporter intentionally omits
// GUI-only representations. Apply therefore also requires the buffer to equal
// the fingerprint captured immediately after the last canonical import, then
// uses the fuller session fingerprint to detect every accounted post-consent
// change. Presentation state, GUI-only nodes/variables and decorative wires are
// content here, not disposable decoration. User-reachable implementation
// state that the public interfaces omit — collapse/disable state, port
// expansion, variable presentation, wire order and wire bubble text — is
// inspected against the exact GraphToolkit implementation shape. Anything the
// guard cannot account for fails closed: Apply is refused rather than
// discarding state the preview did not show.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;
using Unity.GraphToolkit.Editor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    internal static class GraphMigrationBufferGuard
    {
        internal sealed class Capture
        {
            internal Capture(
                bool available,
                string unavailableReason,
                JObject? exportedDocument,
                bool matchesSource,
                string structuralFingerprint)
            {
                Available = available;
                UnavailableReason = unavailableReason;
                ExportedDocument = exportedDocument;
                MatchesSource = matchesSource;
                StructuralFingerprint = structuralFingerprint;
            }

            internal bool Available { get; }
            internal string UnavailableReason { get; }
            internal JObject? ExportedDocument { get; }
            internal bool MatchesSource { get; }
            internal string StructuralFingerprint { get; }
        }

        internal static Capture CaptureBuffer(
            OpWeaveGraph graph,
            string sourceText,
            JObject? sourceDocument)
        {
            if (graph is null) throw new ArgumentNullException(nameof(graph));
            if (sourceText is null) throw new ArgumentNullException(nameof(sourceText));

            Fingerprints fingerprints;
            string structuralReason;
            try
            {
                fingerprints = FingerprintState(graph, out structuralReason);
            }
            catch (Exception)
            {
                fingerprints = new Fingerprints("", "", new JObject());
                structuralReason = "The graph buffer could not be fingerprinted.";
            }
            var structural = fingerprints.Session;
            if (sourceDocument is null)
            {
                return new Capture(false,
                    "The previewed source is not a readable workflow object.",
                    null, false, structural);
            }
            if (structuralReason.Length != 0)
            {
                return new Capture(false, structuralReason, null, false, structural);
            }
            if (graph.canonicalImportFingerprint.Length == 0)
            {
                return new Capture(false,
                    "The graph buffer has no canonical import proof; reload the workflow into the graph before migration.",
                    null, false, structural);
            }
            if (!string.Equals(
                    graph.canonicalImportFingerprint,
                    fingerprints.Destructible,
                    StringComparison.Ordinal))
            {
                return new Capture(false,
                    "The graph buffer is not exactly the canonical imported representation of the workflow source; reload the workflow into the graph before migration.",
                    null, false, structural);
            }

            try
            {
                var sourceRead = WorkflowSerializer.Read(sourceText);
                if (!sourceRead.Ok || sourceRead.Value is null)
                {
                    return new Capture(false,
                        "The previewed source cannot be represented by the workflow document model.",
                        null, false, structural);
                }
                var exported = GraphJsonConverter.Export(graph, sourceRead.Value);
                if (!exported.Ok || exported.Value is null || exported.Diagnostics.Count != 0)
                {
                    return new Capture(false,
                        "The current graph buffer cannot be exported without loss.",
                        null, false, structural);
                }
                var written = WorkflowSerializer.Write(exported.Value);
                var parsed = CanonicalJson.Parse(written);
                if (!parsed.Ok || parsed.Value is not JObject exportedToken)
                {
                    return new Capture(false,
                        "The current graph buffer export is not canonical JSON.",
                        null, false, structural);
                }
                var matchesSource = SameWorkflowContent(sourceDocument, exportedToken);
                return new Capture(true, "", exportedToken, matchesSource, structural);
            }
            catch (Exception)
            {
                return new Capture(false,
                    "The current graph buffer could not be inspected.",
                    null, false, structural);
            }
        }

        internal static bool SameWorkflowContent(JObject first, JObject second)
        {
            if (first is null) throw new ArgumentNullException(nameof(first));
            if (second is null) throw new ArgumentNullException(nameof(second));
            var diff = WorkflowDocumentDiff.Compare(first, second);
            return diff.Compared && diff.Changes.Count == 0;
        }

        private sealed class Fingerprints
        {
            internal Fingerprints(string destructible, string session, JObject destructibleRoot)
            {
                Destructible = destructible;
                Session = session;
                DestructibleRoot = destructibleRoot;
            }

            internal string Destructible { get; }
            internal string Session { get; }
            internal JObject DestructibleRoot { get; }
        }

        private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

            bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class BlackboardScan
        {
            private readonly Dictionary<object, int> _variableOccurrences =
                new Dictionary<object, int>(ReferenceEqualityComparer.Instance);

            internal BlackboardScan(Dictionary<object, string> variableKeys) =>
                VariableKeys = variableKeys;

            internal Dictionary<object, string> VariableKeys { get; }
            internal JArray Sections { get; } = new JArray();
            internal List<object> VariablesInTreeOrder { get; } = new List<object>();
            internal HashSet<object> ActiveGroups { get; } =
                new HashSet<object>(ReferenceEqualityComparer.Instance);
            internal HashSet<object> SeenGroups { get; } =
                new HashSet<object>(ReferenceEqualityComparer.Instance);

            internal void NoteVariable(object variable)
            {
                VariablesInTreeOrder.Add(variable);
                _variableOccurrences.TryGetValue(variable, out var count);
                _variableOccurrences[variable] = count + 1;
            }

            internal int VariableOccurrences(object variable) =>
                _variableOccurrences.TryGetValue(variable, out var count) ? count : 0;
        }

        private const string GtkEnumerationTypeName = "Unity.GraphToolkit.Enumeration";
        private const string GtkGroupModelBaseTypeName = "Unity.GraphToolkit.Editor.GroupModelBase";
        private const string GtkSectionModelTypeName = "Unity.GraphToolkit.Editor.SectionModel";

        // GTK serializes blackboard organization as the ordered section/group
        // item tree, while VariableDeclarationModelBase.ParentGroup is only
        // the runtime inverse rebuilt from that tree. Creation order (the
        // public parameterless GetVariables enumeration) and display order are
        // therefore distinct destructible states. Fingerprint the complete
        // tree and cross-check it against the exact display-order API rather
        // than treating the mandatory default section as a user group — or
        // worse, treating grouping as interchangeable.
        private static JObject BlackboardState(
            OpWeaveGraph graph,
            IReadOnlyList<IVariable> creationVariables,
            Dictionary<object, string> variableKeys,
            List<string> unsupported)
        {
            var state = new JObject();
            var implementation = GraphImplementationObject(graph, unsupported);
            if (implementation is null)
            {
                state["available"] = false;
                return state;
            }

            state["available"] = true;
            state["implementationType"] =
                implementation.GetType().FullName ?? implementation.GetType().Name;

            var displayVariables = new List<IVariable>();
            var displayOrderReadable = true;
            try
            {
                displayVariables.AddRange(graph.GetVariables(SortMethod.Display));
            }
            catch (Exception)
            {
                displayOrderReadable = false;
                unsupported.Add("blackboard variable display order cannot be inspected");
            }
            var displayKeys = new JArray();
            foreach (var variable in displayVariables)
            {
                if (variableKeys.TryGetValue(variable, out var key))
                {
                    displayKeys.Add(key);
                }
                else
                {
                    unsupported.Add("blackboard display order contains a variable outside creation order");
                    displayKeys.Add("<unknown>");
                }
            }
            state["displayOrder"] = displayKeys;

            var scan = new BlackboardScan(variableKeys);
            if (TryReadProperty(implementation, "SectionModels", out var sectionsValue) &&
                sectionsValue is System.Collections.IEnumerable sections)
            {
                var sectionIndex = 0;
                foreach (var section in sections)
                {
                    var path = "section[" + sectionIndex.ToString(CultureInfo.InvariantCulture) + "]";
                    if (section is null)
                    {
                        unsupported.Add("blackboard contains a null section");
                    }
                    else
                    {
                        if (!TypeOrBaseNamed(section.GetType(), GtkSectionModelTypeName))
                        {
                            unsupported.Add("blackboard section implementation " +
                                (section.GetType().FullName ?? section.GetType().Name) +
                                " is not the exact GTK section shape");
                        }
                        scan.Sections.Add(GroupEntry(section, null, path, scan, unsupported));
                    }
                    sectionIndex++;
                }
            }
            else
            {
                unsupported.Add("blackboard sections cannot be inspected");
            }
            state["sections"] = scan.Sections;

            if (displayOrderReadable &&
                !SameObjectSequence(scan.VariablesInTreeOrder, displayVariables))
            {
                unsupported.Add("blackboard section tree order does not match GTK display order");
            }
            foreach (var variable in creationVariables)
            {
                var occurrences = scan.VariableOccurrences(variable);
                if (occurrences != 1)
                {
                    unsupported.Add("variable '" + (variable.Name ?? "") + "' appears " +
                        occurrences.ToString(CultureInfo.InvariantCulture) +
                        " times in the blackboard section tree");
                }
            }
            return state;
        }

        // Sticky notes, placemats and portal declarations live on the GTK
        // graph model outside the node/port/wire/variable projection. A
        // wholesale migration import does not recreate them. Until the import
        // path can prove exact preservation, even one such element is
        // unsupported destructible state and refuses Apply. Portal declarations
        // are counted separately because GTK can leave them as residue after
        // portal nodes disappear. Placeholders and mismatched hidden wire
        // residue are likewise never semantic workflow content.
        private static JObject GraphLevelElementState(
            object? implementation,
            int visibleConnectionCount,
            List<string> unsupported)
        {
            var state = new JObject();
            if (implementation is null)
            {
                state["available"] = false;
                return state;
            }

            state["available"] = true;
            var stickyNotes = ModelCollectionCount(
                implementation, "StickyNoteModels", "graph sticky notes", unsupported);
            var placemats = ModelCollectionCount(
                implementation, "PlacematModels", "graph placemats", unsupported);
            var portalDeclarations = ModelCollectionCount(
                implementation, "PortalDeclarations", "graph wire-portal declarations", unsupported);
            var placeholders = ModelCollectionCount(
                implementation, "Placeholders", "graph placeholders", unsupported);
            var wireModels = ModelCollectionCount(
                implementation, "WireModels", "graph wire models", unsupported);

            state["stickyNoteCount"] = stickyNotes;
            state["placematCount"] = placemats;
            state["portalDeclarationCount"] = portalDeclarations;
            state["placeholderCount"] = placeholders;
            state["wireModelCount"] = wireModels;
            state["visibleConnectionCount"] = visibleConnectionCount;

            if (stickyNotes is > 0)
            {
                unsupported.Add("graph contains sticky note state the migration importer cannot preserve");
            }
            if (placemats is > 0)
            {
                unsupported.Add("graph contains placemat state the migration importer cannot preserve");
            }
            if (portalDeclarations is > 0)
            {
                unsupported.Add("graph contains wire-portal declaration or residue state the migration importer cannot preserve");
            }
            if (placeholders is > 0)
            {
                unsupported.Add("graph contains placeholder or missing-model residue the migration importer cannot preserve");
            }
            if (wireModels is int wireCount && wireCount != visibleConnectionCount)
            {
                unsupported.Add("graph wire-model count " + wireCount.ToString(CultureInfo.InvariantCulture) +
                    " does not match the inspectable node-port connection count " +
                    visibleConnectionCount.ToString(CultureInfo.InvariantCulture));
            }
            return state;
        }

        private static int? ModelCollectionCount(
            object implementation,
            string propertyName,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(implementation, propertyName, out var value) ||
                value is not System.Collections.IEnumerable values)
            {
                unsupported.Add(owner + " cannot be inspected");
                return null;
            }
            var count = 0;
            foreach (var _ in values)
            {
                count++;
            }
            return count;
        }

        private static bool SameObjectSequence(
            IReadOnlyList<object> first,
            IReadOnlyList<IVariable> second)
        {
            if (first.Count != second.Count)
            {
                return false;
            }
            for (var index = 0; index < first.Count; index++)
            {
                if (!ReferenceEquals(first[index], second[index]))
                {
                    return false;
                }
            }
            return true;
        }

        private static object? GraphImplementationObject(OpWeaveGraph graph, List<string> unsupported)
        {
            for (var type = graph.GetType(); type is not null; type = type.BaseType)
            {
                var field = type.GetField("m_Implementation",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (field is null)
                {
                    continue;
                }
                try
                {
                    var implementation = field.GetValue(graph);
                    if (implementation is not null)
                    {
                        return implementation;
                    }
                }
                catch (Exception e) when (e is TargetInvocationException ||
                    e is ArgumentException || e is InvalidOperationException ||
                    e is NotSupportedException || e is MethodAccessException ||
                    e is FieldAccessException)
                {
                    // Fall through to the fail-closed diagnostic below.
                }
                break;
            }
            unsupported.Add("graph blackboard implementation state cannot be inspected");
            return null;
        }

        private static JObject GroupEntry(
            object group,
            object? expectedParent,
            string path,
            BlackboardScan scan,
            List<string> unsupported)
        {
            var owner = "blackboard group '" + path + "'";
            var state = new JObject
            {
                ["implementationType"] = group.GetType().FullName ?? group.GetType().Name,
                ["guid"] = ReflectedValue(group, "Guid", owner, unsupported),
                ["title"] = ReflectedValue(group, "Title", owner, unsupported),
                ["capabilities"] = ReflectedValueList(group, "Capabilities", owner, unsupported),
            };

            if (!scan.SeenGroups.Add(group))
            {
                unsupported.Add(owner + " appears more than once in the blackboard section tree");
            }
            if (scan.ActiveGroups.Contains(group))
            {
                unsupported.Add(owner + " contains a blackboard group cycle");
                state["items"] = new JArray();
                return state;
            }

            if (TryReadProperty(group, "ParentGroup", out var parent))
            {
                if (!ReferenceEquals(parent, expectedParent))
                {
                    unsupported.Add(owner + " parent-group inverse state is inconsistent");
                }
            }
            else
            {
                unsupported.Add(owner + " property 'ParentGroup' cannot be inspected");
            }

            var itemEntries = new JArray();
            if (TryReadProperty(group, "Items", out var itemsValue) &&
                itemsValue is System.Collections.IEnumerable items)
            {
                scan.ActiveGroups.Add(group);
                try
                {
                    var itemIndex = 0;
                    foreach (var item in items)
                    {
                        var itemPath = path + "/" + itemIndex.ToString(CultureInfo.InvariantCulture);
                        if (item is null)
                        {
                            unsupported.Add(owner + " contains a null item");
                            itemEntries.Add(new JObject
                            {
                                ["index"] = itemIndex,
                                ["kind"] = "null",
                            });
                        }
                        else if (scan.VariableKeys.TryGetValue(item, out var variableKey))
                        {
                            scan.NoteVariable(item);
                            if (TryReadProperty(item, "ParentGroup", out var variableParent))
                            {
                                if (!ReferenceEquals(variableParent, group))
                                {
                                    unsupported.Add(owner + " variable '" + variableKey +
                                        "' parent-group inverse state is inconsistent");
                                }
                            }
                            else
                            {
                                unsupported.Add(owner + " variable '" + variableKey +
                                    "' property 'ParentGroup' cannot be inspected");
                            }
                            itemEntries.Add(new JObject
                            {
                                ["index"] = itemIndex,
                                ["kind"] = "variable",
                                ["variable"] = variableKey,
                            });
                        }
                        else if (TypeOrBaseNamed(item.GetType(), GtkGroupModelBaseTypeName))
                        {
                            if (TypeOrBaseNamed(item.GetType(), GtkSectionModelTypeName))
                            {
                                unsupported.Add(owner + " contains a nested section shape the migration guard cannot prove");
                            }
                            itemEntries.Add(new JObject
                            {
                                ["index"] = itemIndex,
                                ["kind"] = "group",
                                ["group"] = GroupEntry(item, group, itemPath, scan, unsupported),
                            });
                        }
                        else
                        {
                            unsupported.Add(owner + " contains unknown blackboard item type " +
                                (item.GetType().FullName ?? item.GetType().Name));
                            itemEntries.Add(new JObject
                            {
                                ["index"] = itemIndex,
                                ["kind"] = "unknown",
                                ["implementationType"] = item.GetType().FullName ?? item.GetType().Name,
                            });
                        }
                        itemIndex++;
                    }
                }
                finally
                {
                    scan.ActiveGroups.Remove(group);
                }
            }
            else
            {
                unsupported.Add(owner + " property 'Items' cannot be inspected");
            }
            state["items"] = itemEntries;
            return state;
        }

        private static bool TypeOrBaseNamed(Type type, string fullName)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (string.Equals(current.FullName, fullName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        // The fingerprint recorded by Import. It covers only state a later
        // wholesale import can destroy or recreate: nodes, their presentation
        // and options, ports/constants, variables, wires and the OpWeave
        // carriers/provenance. Sync metadata is deliberately absent because a
        // successful publication/reload may legitimately update it without
        // making the imported buffer noncanonical. The pending migration
        // overlay is likewise outside the canonical content zero point because
        // successful publication clears it without reimporting; it remains in
        // the session fingerprint and participates in semantic export.
        internal static string FingerprintDestructibleState(
            OpWeaveGraph graph, out string unavailableReason)
        {
            try
            {
                return FingerprintState(graph, out unavailableReason).Destructible;
            }
            catch (Exception)
            {
                unavailableReason = "The graph buffer could not be fingerprinted.";
                return "";
            }
        }

        /// <summary>
        /// Whether <paramref name="graph"/> still is what its last import built.
        /// </summary>
        internal static bool IsCanonicalImport(OpWeaveGraph graph) =>
            graph.canonicalImportFingerprint.Length != 0 &&
            FingerprintDestructibleState(graph, out var reason) == graph.canonicalImportFingerprint &&
            reason.Length == 0;

        /// <summary>
        /// Makes the current state the one a migration may replace. Without a
        /// complete account it stores no proof, and a later migration preview
        /// fails closed instead of guessing.
        /// </summary>
        internal static void RecordCanonicalImport(OpWeaveGraph graph)
        {
            var fingerprint = FingerprintDestructibleState(graph, out var reason);
            graph.canonicalImportFingerprint = reason.Length == 0 ? fingerprint : "";
        }

        // A deterministic account of the destructible editor buffer plus the
        // sync metadata relevant to one consent session. The destructible half
        // is compared with the canonical post-import zero point; the session
        // half is compared before and after consent. The OpWeave graph node
        // vocabulary is deliberately small. A node, port, option or value
        // outside the inspectable OwValue/OwControl vocabulary is not guessed
        // at: the guard reports unavailable and Apply fails closed.
        private static Fingerprints FingerprintState(OpWeaveGraph graph, out string unavailableReason)
        {
            unavailableReason = "";
            var unsupported = new List<string>();
            var nodeKeys = new Dictionary<INode, string>();
            var nodeEntries = new List<string>();
            var connections = new List<string>();
            var nodes = graph.GetNodes().ToList();
            var nodeIndex = 0;
            foreach (var node in nodes)
            {
                var key = "n" + nodeIndex.ToString(CultureInfo.InvariantCulture);
                nodeKeys[node] = key;
                nodeEntries.Add(NodeEntry(node, key, nodeIndex, unsupported));
                nodeIndex++;
            }
            nodeIndex = 0;
            foreach (var node in nodes)
            {
                foreach (var port in node.GetOutputPorts())
                {
                    // Wire order and wire-local presentation are destructible
                    // editor state. The public IPort connection enumeration
                    // does not expose either, so the exact GTK implementation
                    // is inspected reflectively; if that implementation is not
                    // the one this guard can account for, the guard fails
                    // closed instead of treating the wires as interchangeable.
                    var wires = ConnectedWires(port, unsupported);
                    var wireIndex = 0;
                    foreach (var wire in wires)
                    {
                        var target = WireTargetPort(wire, port, unsupported);
                        var targetNode = target is null ? null : INodeExtensions.GetNode(target);
                        if (target is null || targetNode is null ||
                            !nodeKeys.TryGetValue(targetNode, out var targetKey))
                        {
                            unsupported.Add("a wire whose endpoint is not a graph node");
                            wireIndex++;
                            continue;
                        }
                        connections.Add(string.Join("\u001f",
                            "n" + nodeIndex.ToString(CultureInfo.InvariantCulture),
                            port.Name,
                            targetKey,
                            target.Name,
                            wireIndex.ToString(CultureInfo.InvariantCulture),
                            WireEntry(wire, port, wireIndex, unsupported)));
                        wireIndex++;
                    }
                }
                nodeIndex++;
            }

            var variables = new List<string>();
            var variableList = graph.GetVariables().ToList();
            var variableKeys = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
            for (var variableIndex = 0; variableIndex < variableList.Count; variableIndex++)
            {
                var variable = variableList[variableIndex];
                variableKeys[variable] = "v" + variableIndex.ToString(CultureInfo.InvariantCulture);
                variables.Add(VariableEntry(variable, unsupported));
            }
            var blackboard = BlackboardState(graph, variableList, variableKeys, unsupported);
            var graphImplementation = GraphImplementationObject(graph, unsupported);
            var graphLevelElements = GraphLevelElementState(
                graphImplementation, connections.Count, unsupported);

            var importedTokens = new JArray();
            foreach (var token in graph.importedTokens)
            {
                importedTokens.Add(token);
            }
            var destructibleRoot = new JObject
            {
                ["format"] = 3,
                ["blackboard"] = blackboard,
                ["graphLevelElements"] = graphLevelElements,
                ["carriedJson"] = graph.carriedJson,
                ["connections"] = new JArray(connections),
                ["importedTokens"] = importedTokens,
                ["nodes"] = new JArray(nodeEntries),
                ["variables"] = new JArray(variables),
            };
            var destructible = CanonicalJson.Sha256(destructibleRoot);
            var session = CanonicalJson.Sha256(new JObject
            {
                ["canonicalImportFingerprint"] = graph.canonicalImportFingerprint,
                ["destructible"] = destructible,
                ["jsonPath"] = graph.jsonPath,
                ["pendingMigrationJson"] = graph.pendingMigrationJson,
                ["syncedBytesHash"] = graph.syncedBytesHash,
                ["syncedGuiOwnedHash"] = graph.syncedGuiOwnedHash,
                ["syncedJson"] = graph.syncedJson,
                ["syncedWorkflowHash"] = graph.syncedWorkflowHash,
            });
            if (unsupported.Count != 0)
            {
                unsupported.Sort(StringComparer.Ordinal);
                unavailableReason =
                    "The graph contains editor state the migration guard cannot prove: " +
                    string.Join("; ", unsupported) + ".";
            }
            return new Fingerprints(destructible, session, destructibleRoot);
        }

        // Test and failure-diagnosis access to the exact canonical state behind
        // Destructible. The hash remains the production proof; this token is
        // never trusted as a substitute for it.
        internal static JObject DestructibleStateForDiagnostics(
            OpWeaveGraph graph, out string unavailableReason)
        {
            try
            {
                return (JObject)FingerprintState(graph, out unavailableReason)
                    .DestructibleRoot.DeepClone();
            }
            catch (Exception)
            {
                unavailableReason = "The graph buffer could not be fingerprinted.";
                return new JObject();
            }
        }

        private static string NodeEntry(
            INode node, string key, int index, List<string> unsupported)
        {
            var kind = node.GetType().FullName ?? node.GetType().Name;
            var specific = new JObject();
            if (node is StartNode start)
            {
                kind = "start";
                specific["nodeId"] = start.nodeId;
                specific["extrasJson"] = start.extrasJson;
                specific["importToken"] = start.importToken;
            }
            else if (node is OperationNode operation)
            {
                kind = "operation";
                specific["operationId"] = operation.operationId;
                specific["version"] = operation.version;
                specific["nodeId"] = operation.nodeId;
                specific["extrasJson"] = operation.extrasJson;
                specific["importToken"] = operation.importToken;
            }
            else if (node is IVariableNode variableNode)
            {
                kind = "variable";
                var variable = variableNode.Variable;
                specific["name"] = variable?.Name ?? "";
                specific["variableKind"] = variable?.VariableKind.ToString() ?? "";
                specific["dataType"] = variable?.DataType?.AssemblyQualifiedName ?? "";
                if (variable is not null && variable.DataType != typeof(OwValue))
                {
                    unsupported.Add("variable '" + (variable.Name ?? "") + "' of type " +
                        variable.DataType.FullName);
                }
            }
            else if (node is IConstantNode constant)
            {
                kind = "constant";
                specific["dataType"] = constant.DataType?.AssemblyQualifiedName ?? "";
                if (constant.DataType != typeof(OwValue))
                {
                    unsupported.Add("constant node of type " +
                        (constant.DataType?.FullName ?? "<unknown>"));
                }
                else if (constant.TryGetValue<OwValue>(out var constantValue))
                {
                    specific["json"] = constantValue?.json ?? "";
                }
            }
            else
            {
                unsupported.Add("node kind " + kind);
            }

            return CanonicalJson.Serialize(new JObject
            {
                ["index"] = index,
                ["key"] = key,
                ["kind"] = kind,
                ["position"] = Position(node.Position),
                ["title"] = NullableText(node.Title),
                // The policy note is derived from extrasJson. The toolkit's own
                // texts without it are no subtitle and the title as tooltip.
                ["subtitle"] = NullableText(
                    node.Subtitle == OperationNode.PolicyNoteTitle ? null : node.Subtitle),
                ["tooltip"] = NullableText(
                    node.Tooltip == OperationNode.PolicyNote ? node.Title : node.Tooltip),
                ["defaultColor"] = ColorValue(node.DefaultColor),
                ["options"] = NodeOptions(node, unsupported),
                ["implementation"] = NodeImplementationState(node, unsupported),
                ["specific"] = specific,
                ["inputPorts"] = Ports(node.GetInputPorts(), unsupported),
                ["outputPorts"] = Ports(node.GetOutputPorts(), unsupported),
            });
        }

        // Unity GraphToolkit keeps several user-reachable, serialized node
        // details outside the public INode contract (collapse, mode, enable
        // state and preview state are the important examples in 6000.5).
        // They are part of the destructible buffer whether or not Unity made
        // them public. Reflection is used only as an inspection boundary: if
        // the implementation shape is absent, unreadable or richer than the
        // supported OpWeave vocabulary, the guard reports unsupported state
        // and Apply fails closed.
        private static JObject NodeImplementationState(INode node, List<string> unsupported)
        {
            var source = NodeImplementationObject(node, unsupported);
            var state = new JObject();
            if (source is null)
            {
                state["available"] = false;
                return state;
            }

            var owner = "node '" + (node.Title ?? "") + "' implementation";
            state["available"] = true;
            state["implementationType"] = source.GetType().FullName ?? source.GetType().Name;
            state["guid"] = ReflectedValue(source, "Guid", owner, unsupported);
            state["collapsed"] = ReflectedValue(source, "Collapsed", owner, unsupported);
            state["currentModeIndex"] = ReflectedValue(source, "CurrentModeIndex", owner, unsupported);
            state["modes"] = ReflectedStringList(source, "Modes", owner, unsupported);
            state["state"] = ReflectedValue(source, "State", owner, unsupported);
            state["spawnFlags"] = ReflectedValue(source, "SpawnFlags", owner, unsupported);
            state["iconTypeString"] = ReflectedValue(source, "IconTypeString", owner, unsupported);
            state["elementColor"] = ElementColorState(source, owner, unsupported);
            state["hasNodePreview"] = ReflectedValue(source, "HasNodePreview", owner, unsupported);
            state["destroyed"] = ReflectedValue(source, "Destroyed", owner, unsupported);
            if (TryReadProperty(source, "NodePreviewModel", out var preview))
            {
                state["nodePreviewPresent"] = preview is not null;
                if (preview is not null)
                {
                    unsupported.Add(owner + " has node-preview state the migration guard cannot prove");
                }
            }
            else
            {
                unsupported.Add(owner + " property 'NodePreviewModel' cannot be inspected");
                state["nodePreviewPresent"] = "<unavailable>";
            }
            return state;
        }

        // ElementColor is a serialized value object separate from the public
        // mutable DefaultColor. Its effective Color getter deliberately hides
        // the serialized color whenever HasUserColor is false. Exact
        // 6000.5.11f1 UnityEngine.Color equality is approximate, not byte
        // equality: SetColor derives HasUserColor through that approximate
        // DefaultColor != value comparison and writes the assigned bytes only
        // when approximate equality against the prior serialized bytes returns
        // false. When DefaultColor is constant and the prior serialized color
        // is approximately unequal to it, reset writes the default bytes. When
        // the prior color is byte-distinct but approximately equal, the same
        // reset clears the user-color flag while leaving those prior bytes in
        // m_Color. Ordinary assignment of a byte-distinct near-default color
        // can create the same hidden serialized state without foreign or
        // corrupt data. Those hidden fields still persist in the graph asset
        // and can disagree with the canonical import even when the effective
        // color looks default, so fingerprint the exact serialized fields,
        // cross-checked against the public flag, rather than treating
        // effective color as the whole destructible state. Floating-point
        // channels are encoded by endian-independent IEEE-754 bit pattern,
        // not runtime-specific round-trip decimal text, so signed zero and
        // NaN payload bits reflected from the serialized state remain distinct.
        private static JToken ElementColorState(
            object source,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(source, "ElementColor", out var elementColor) ||
                elementColor is null)
            {
                unsupported.Add(owner + " property 'ElementColor' cannot be inspected");
                return "<unavailable>";
            }

            var colorOwner = owner + " element color";
            var state = new JObject
            {
                ["implementationType"] = elementColor.GetType().FullName ?? elementColor.GetType().Name,
                ["hasUserColor"] = ReflectedValue(
                    elementColor, "HasUserColor", colorOwner, unsupported),
                ["serializedHasUserColor"] = ReflectedFieldValue(
                    elementColor, "m_HasUserColor", colorOwner, unsupported),
                ["serializedColor"] = ReflectedFieldValue(
                    elementColor, "m_Color", colorOwner, unsupported),
            };
            if (!string.Equals(
                    state["hasUserColor"]?.Value<string>(),
                    state["serializedHasUserColor"]?.Value<string>(),
                    StringComparison.Ordinal))
            {
                unsupported.Add(colorOwner + " public and serialized user-color flags are inconsistent");
            }
            return state;
        }

        private static bool TryReadField(
            object source,
            string name,
            out object? value)
        {
            value = null;
            for (var type = source.GetType(); type is not null; type = type.BaseType)
            {
                var field = type.GetField(name,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field is null)
                {
                    continue;
                }
                try
                {
                    value = field.GetValue(source);
                    return true;
                }
                catch (Exception e) when (e is TargetInvocationException ||
                    e is ArgumentException || e is InvalidOperationException ||
                    e is NotSupportedException || e is MethodAccessException ||
                    e is FieldAccessException)
                {
                    return false;
                }
            }
            return false;
        }

        private static string ReflectedFieldValue(
            object source,
            string name,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadField(source, name, out var value))
            {
                unsupported.Add(owner + " field '" + name + "' cannot be inspected");
                return "<unavailable>";
            }
            if (!TryEncodeInspectableValue(value, out var encoded))
            {
                unsupported.Add(owner + " field '" + name + "' of type " +
                    (value?.GetType().FullName ?? "<null>") + " cannot be fingerprinted");
                return "<unavailable>";
            }
            return encoded;
        }

        private static object? NodeImplementationObject(INode node, List<string> unsupported)
        {
            var type = node.GetType();
            if (HasInstanceProperty(type, "Collapsed"))
            {
                // Constant and variable node implementations are themselves
                // internal NodeModel implementations.
                return node;
            }

            // User node facades keep their serialized implementation in the
            // Node.m_Implementation field. Walk the hierarchy explicitly: the
            // field is non-public and is not returned when only the concrete
            // OpWeave node type is queried.
            for (var current = type; current is not null; current = current.BaseType)
            {
                var field = current.GetField("m_Implementation",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (field is null)
                {
                    continue;
                }
                try
                {
                    var implementation = field.GetValue(node);
                    if (implementation is not null)
                    {
                        return implementation;
                    }
                }
                catch (Exception e) when (e is TargetInvocationException ||
                    e is ArgumentException || e is InvalidOperationException ||
                    e is NotSupportedException || e is MethodAccessException ||
                    e is FieldAccessException)
                {
                    // Try the interface-member fallback below before failing
                    // closed; reflection access details differ across Unity
                    // runtimes even when the implementation shape is the same.
                }
            }

            // Fallback for another GTK facade shape. INode.NodeModel is an
            // internal interface member in 6000.5, so use it only when the
            // direct implementation/field shape above is unavailable.
            var interfaceProperty = typeof(INode).GetProperty("NodeModel",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (interfaceProperty is not null)
            {
                try
                {
                    var implementation = interfaceProperty.GetValue(node);
                    if (implementation is not null)
                    {
                        return implementation;
                    }
                }
                catch (Exception e) when (e is TargetInvocationException ||
                    e is ArgumentException || e is InvalidOperationException ||
                    e is NotSupportedException || e is MethodAccessException)
                {
                    // Fall through to the fail-closed diagnostic below.
                }
            }
            unsupported.Add("node kind " + type.FullName +
                " implementation state cannot be inspected");
            return null;
        }

        private static bool HasInstanceProperty(Type type, string name) =>
            type.GetProperty(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is not null;

        private static bool TryReadProperty(
            object source,
            string name,
            out object? value)
        {
            value = null;
            var property = source.GetType().GetProperty(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property is null)
            {
                return false;
            }
            try
            {
                value = property.GetValue(source);
                return true;
            }
            catch (Exception e) when (e is TargetInvocationException ||
                e is ArgumentException || e is InvalidOperationException ||
                e is NotSupportedException || e is MethodAccessException)
            {
                return false;
            }
        }

        private static string ReflectedValue(
            object source,
            string name,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(source, name, out var value))
            {
                unsupported.Add(owner + " property '" + name + "' cannot be inspected");
                return "<unavailable>";
            }
            if (!TryEncodeInspectableValue(value, out var encoded))
            {
                unsupported.Add(owner + " property '" + name + "' of type " +
                    (value?.GetType().FullName ?? "<null>") + " cannot be fingerprinted");
                return "<unavailable>";
            }
            return encoded;
        }

        private static JToken ReflectedStringList(
            object source,
            string name,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(source, name, out var value) ||
                value is not System.Collections.IEnumerable values)
            {
                unsupported.Add(owner + " property '" + name + "' cannot be inspected");
                return "<unavailable>";
            }
            var array = new JArray();
            foreach (var item in values)
            {
                if (item is string text)
                {
                    array.Add(text);
                }
                else
                {
                    unsupported.Add(owner + " property '" + name + "' contains a non-string mode");
                    array.Add("<unsupported>");
                }
            }
            return array;
        }

        private static JToken ReflectedValueList(
            object source,
            string name,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(source, name, out var value) ||
                value is not System.Collections.IEnumerable values)
            {
                unsupported.Add(owner + " property '" + name + "' cannot be inspected");
                return "<unavailable>";
            }
            var array = new JArray();
            foreach (var item in values)
            {
                if (TryEncodeInspectableValue(item, out var encoded))
                {
                    array.Add(encoded);
                }
                else
                {
                    unsupported.Add(owner + " property '" + name + "' contains a value of type " +
                        (item?.GetType().FullName ?? "<null>") + " that cannot be fingerprinted");
                    array.Add("<unsupported>");
                }
            }
            return array;
        }

        private static List<object> ConnectedWires(IPort port, List<string> unsupported)
        {
            var empty = new List<object>();
            var method = port.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "GetConnectedWires" &&
                    m.GetParameters().Length == 0);
            if (method is null)
            {
                unsupported.Add("port '" + port.Name + "' connected wires cannot be inspected");
                return empty;
            }
            try
            {
                if (method.Invoke(port, null) is System.Collections.IEnumerable wires)
                {
                    return wires.Cast<object>().ToList();
                }
            }
            catch (Exception e) when (e is TargetInvocationException ||
                e is ArgumentException || e is InvalidOperationException ||
                e is NotSupportedException || e is MethodAccessException)
            {
                // Fall through to the fail-closed diagnostic below.
            }
            unsupported.Add("port '" + port.Name + "' connected wires cannot be inspected");
            return empty;
        }

        private static IPort? WireTargetPort(
            object wire,
            IPort sourcePort,
            List<string> unsupported)
        {
            if (!TryReadProperty(wire, "FromPort", out var from) ||
                !TryReadProperty(wire, "ToPort", out var to))
            {
                unsupported.Add("a wire endpoint cannot be inspected");
                return null;
            }
            if (!ReferenceEquals(from, sourcePort) || to is not IPort target)
            {
                unsupported.Add("a wire endpoint cannot be matched to its public port");
                return null;
            }
            return target;
        }

        private static string WireEntry(
            object wire,
            IPort sourcePort,
            int wireIndex,
            List<string> unsupported)
        {
            return CanonicalJson.Serialize(new JObject
            {
                ["index"] = wireIndex,
                ["wireType"] = wire.GetType().FullName ?? wire.GetType().Name,
                ["guid"] = ReflectedValue(wire, "Guid", "a wire", unsupported),
                ["wireOrder"] = WireOrder(sourcePort, wire, unsupported),
                ["hasCustomBubbleText"] = ReflectedValue(
                    wire, "HasCustomWireBubbleText", "a wire", unsupported),
                ["bubbleText"] = ReflectedValue(
                    wire, "WireBubbleText", "a wire", unsupported),
            });
        }

        private static string WireOrder(
            IPort port,
            object wire,
            List<string> unsupported)
        {
            var method = port.GetType().GetMethods(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(m => m.Name == "GetWireOrder" &&
                    m.GetParameters().Length == 1 &&
                    m.GetParameters()[0].ParameterType.IsInstanceOfType(wire));
            if (method is null)
            {
                unsupported.Add("wire order on port '" + port.Name + "' cannot be inspected");
                return "<unavailable>";
            }
            try
            {
                var value = method.Invoke(port, new[] { wire });
                if (TryEncodeInspectableValue(value, out var encoded))
                {
                    return encoded;
                }
            }
            catch (Exception e) when (e is TargetInvocationException ||
                e is ArgumentException || e is InvalidOperationException ||
                e is NotSupportedException || e is MethodAccessException)
            {
                // Fall through to the fail-closed diagnostic below.
            }
            unsupported.Add("wire order on port '" + port.Name + "' cannot be inspected");
            return "<unavailable>";
        }

        private static JArray NodeOptions(INode node, List<string> unsupported)
        {
            var array = new JArray();
            foreach (var option in node.NodeOptions)
            {
                var dataType = option.DataType;
                var value = "<unavailable>";
                if (dataType is null)
                {
                    unsupported.Add("node option '" + (option.Name ?? "") + "' with no inspectable type");
                }
                else
                {
                    try
                    {
                        var args = new object?[] { option, null };
                        var invoked = s_tryGetOptionValue
                            .MakeGenericMethod(dataType)
                            .Invoke(null, args);
                        if (!(invoked is bool read) || !read)
                        {
                            unsupported.Add("node option '" + (option.Name ?? "") + "' whose value cannot be read");
                        }
                        else if (!TryEncodeInspectableValue(args[1], out value))
                        {
                            unsupported.Add("node option '" + (option.Name ?? "") + "' of type " +
                                dataType.FullName);
                        }
                    }
                    catch (Exception e) when (e is TargetInvocationException ||
                        e is ArgumentException || e is InvalidOperationException ||
                        e is NotSupportedException || e is MethodAccessException)
                    {
                        unsupported.Add("node option '" + (option.Name ?? "") + "' whose value cannot be read");
                    }
                }
                array.Add(CanonicalJson.Serialize(new JObject
                {
                    ["name"] = NullableText(option.Name),
                    ["displayName"] = NullableText(option.DisplayName),
                    ["tooltip"] = NullableText(option.Tooltip),
                    ["dataType"] = dataType?.AssemblyQualifiedName ?? "",
                    ["value"] = value,
                }));
            }
            return array;
        }

        private static readonly MethodInfo s_tryGetOptionValue =
            typeof(GraphMigrationBufferGuard).GetMethod(
                nameof(TryGetOptionValue), BindingFlags.NonPublic | BindingFlags.Static)!;

        private static bool TryGetOptionValue<T>(INodeOption option, out T value) =>
            option.TryGetValue(out value);

        private static bool TryEncodeInspectableValue(object? value, out string encoded)
        {
            if (value is null)
            {
                encoded = "null";
                return true;
            }
            switch (value)
            {
                case OwValue owValue:
                    encoded = "OwValue:" + (owValue.json ?? "");
                    return true;
                case OwControl:
                    encoded = "OwControl:marker";
                    return true;
                case string text:
                    encoded = "string:" + text;
                    return true;
                case bool boolean:
                    encoded = boolean ? "bool:true" : "bool:false";
                    return true;
                case Color color:
                    encoded = "Color:" + ColorValue(color);
                    return true;
                case Vector2 vector:
                    encoded = "Vector2:" + Position(vector);
                    return true;
                case Vector3 vector:
                    encoded = "Vector3:bits:" + SingleBits(vector.x) + "," +
                        SingleBits(vector.y) + "," +
                        SingleBits(vector.z);
                    return true;
                case Vector4 vector:
                    encoded = "Vector4:bits:" + SingleBits(vector.x) + "," +
                        SingleBits(vector.y) + "," +
                        SingleBits(vector.z) + "," +
                        SingleBits(vector.w);
                    return true;
                case Quaternion quaternion:
                    encoded = "Quaternion:bits:" + SingleBits(quaternion.x) + "," +
                        SingleBits(quaternion.y) + "," +
                        SingleBits(quaternion.z) + "," +
                        SingleBits(quaternion.w);
                    return true;
                case Hash128 hash:
                    encoded = "Hash128:" + hash.ToString();
                    return true;
                case Enum enumeration:
                    encoded = "enum:" + enumeration.GetType().AssemblyQualifiedName + ":" +
                        enumeration.ToString();
                    return true;
            }
            if (TryEncodeGtkEnumeration(value, out encoded))
            {
                return true;
            }
            var type = value.GetType();
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                case TypeCode.Decimal:
                    encoded = type.FullName + ":" +
                        Convert.ToString(value, CultureInfo.InvariantCulture);
                    return true;
                case TypeCode.Single:
                    encoded = type.FullName + ":bits:" + SingleBits((float)value);
                    return true;
                case TypeCode.Double:
                    encoded = type.FullName + ":bits:" + DoubleBits((double)value);
                    return true;
                case TypeCode.Char:
                    encoded = type.FullName + ":" + ((int)(char)value)
                        .ToString(CultureInfo.InvariantCulture);
                    return true;
            }
            encoded = "";
            return false;
        }

        // Unity 6000.5 GTK implements PortType and Capabilities as reference
        // objects derived from Unity.GraphToolkit.Enumeration, not as
        // System.Enum values. The exact base contract is Id:int plus
        // Name:string. Encode that contract reflectively, together with the
        // concrete type identity. This is deliberately stricter than GTK's
        // subclass-tolerant equality: a false mismatch only refuses Apply,
        // while collapsing distinct shapes could destroy state silently. If
        // the base shape or either member is absent or has an unexpected
        // type, the value remains unencodable and the caller fails closed.
        private static bool TryEncodeGtkEnumeration(object value, out string encoded)
        {
            encoded = "";
            var valueType = value.GetType();
            Type? enumerationType = null;
            for (var current = valueType; current is not null; current = current.BaseType)
            {
                if (string.Equals(current.FullName, GtkEnumerationTypeName, StringComparison.Ordinal))
                {
                    enumerationType = current;
                    break;
                }
            }
            if (enumerationType is null)
            {
                return false;
            }

            var idProperty = enumerationType.GetProperty("Id",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var nameProperty = enumerationType.GetProperty("Name",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (idProperty is null || idProperty.PropertyType != typeof(int) ||
                nameProperty is null || nameProperty.PropertyType != typeof(string))
            {
                return false;
            }
            if (!TryReadProperty(value, "Id", out var idValue) || idValue is not int id ||
                !TryReadProperty(value, "Name", out var nameValue) || nameValue is not string name)
            {
                return false;
            }

            encoded = "gtkEnumeration:" + CanonicalJson.Serialize(new JObject
            {
                ["type"] = valueType.AssemblyQualifiedName ?? valueType.FullName ?? valueType.Name,
                ["id"] = id,
                ["name"] = name,
            });
            return true;
        }

        private static JToken NullableText(string? value) =>
            value is null ? JValue.CreateNull() : new JValue(value);

        // Fingerprint floating-point state by the exact binary bits reflection
        // reads, normalized only for processor byte order. Numeric round-trip
        // text is not sufficient for this contract: it is runtime-specific for
        // signed zero on older runtimes and cannot represent distinct NaN
        // payloads. The lowercase hexadecimal form is canonical and stable in
        // the fingerprint input regardless of host endianness.
        private static string SingleBits(float value)
        {
            var bytes = BitConverter.GetBytes(value);
            var bits = BitConverter.IsLittleEndian
                ? (uint)bytes[0] |
                    ((uint)bytes[1] << 8) |
                    ((uint)bytes[2] << 16) |
                    ((uint)bytes[3] << 24)
                : (uint)bytes[3] |
                    ((uint)bytes[2] << 8) |
                    ((uint)bytes[1] << 16) |
                    ((uint)bytes[0] << 24);
            return bits.ToString("x8", CultureInfo.InvariantCulture);
        }

        private static string DoubleBits(double value)
        {
            var bytes = BitConverter.GetBytes(value);
            ulong bits = 0;
            for (var index = 0; index < bytes.Length; index++)
            {
                var shift = BitConverter.IsLittleEndian
                    ? index * 8
                    : (bytes.Length - 1 - index) * 8;
                bits |= (ulong)bytes[index] << shift;
            }
            return bits.ToString("x16", CultureInfo.InvariantCulture);
        }

        private static string ColorValue(Color color) =>
            "bits:" + SingleBits(color.r) + "," +
            SingleBits(color.g) + "," +
            SingleBits(color.b) + "," +
            SingleBits(color.a);

        private static JObject PortImplementationState(IPort port, List<string> unsupported)
        {
            var owner = "port '" + port.Name + "' implementation";
            var source = (object)port;
            var state = new JObject
            {
                ["implementationType"] = source.GetType().FullName ?? source.GetType().Name,
                ["guid"] = ReflectedValue(source, "Guid", owner, unsupported),
                ["portType"] = ReflectedValue(source, "PortType", owner, unsupported),
                ["options"] = ReflectedValue(source, "Options", owner, unsupported),
                ["orientation"] = ReflectedValue(source, "Orientation", owner, unsupported),
                ["capacity"] = ReflectedValue(source, "Capacity", owner, unsupported),
                ["isExpandable"] = ReflectedValue(source, "IsExpandable", owner, unsupported),
                ["isExpandedSelf"] = ReflectedValue(source, "IsExpandedSelf", owner, unsupported),
                ["areAncestorsExpanded"] = ReflectedValue(source, "AreAncestorsExpanded", owner, unsupported),
                ["isAutomatic"] = ReflectedValue(source, "IsAutomatic", owner, unsupported),
                ["isPolymorphic"] = ReflectedValue(source, "IsPolymorphic", owner, unsupported),
                ["embeddedConstant"] = ReflectedConstantState(source, "EmbeddedValue", owner, unsupported),
            };

            if (TryReadProperty(source, "ParentPort", out var parent))
            {
                state["parentPortPresent"] = parent is not null;
                if (parent is not null)
                {
                    unsupported.Add(owner + " is a sub-port shape the migration guard cannot prove");
                }
            }
            else
            {
                unsupported.Add(owner + " property 'ParentPort' cannot be inspected");
                state["parentPortPresent"] = "<unavailable>";
            }

            if (TryReadProperty(source, "SubPorts", out var subPorts) &&
                subPorts is System.Collections.IEnumerable subPortValues)
            {
                var count = 0;
                foreach (var _ in subPortValues)
                {
                    count++;
                }
                state["subPortCount"] = count;
                if (count != 0)
                {
                    unsupported.Add(owner + " has sub-port state the migration guard cannot prove");
                }
            }
            else
            {
                unsupported.Add(owner + " property 'SubPorts' cannot be inspected");
                state["subPortCount"] = "<unavailable>";
            }

            if (TryReadProperty(source, "PolymorphicPortHandler", out var handler))
            {
                state["polymorphicHandlerPresent"] = handler is not null;
                if (handler is not null)
                {
                    unsupported.Add(owner + " has polymorphic-port state the migration guard cannot prove");
                }
            }
            else
            {
                unsupported.Add(owner + " property 'PolymorphicPortHandler' cannot be inspected");
                state["polymorphicHandlerPresent"] = "<unavailable>";
            }
            return state;
        }

        private static JToken ReflectedConstantState(
            object source,
            string propertyName,
            string owner,
            List<string> unsupported)
        {
            if (!TryReadProperty(source, propertyName, out var constant))
            {
                unsupported.Add(owner + " property '" + propertyName + "' cannot be inspected");
                return "<unavailable>";
            }
            if (constant is null)
            {
                return JValue.CreateNull();
            }
            var constantOwner = owner + " constant '" + propertyName + "'";
            string typeName = "";
            Type? inspectedType = null;
            if (TryReadProperty(constant, "Type", out var constantType) && constantType is Type type)
            {
                inspectedType = type;
                typeName = type.AssemblyQualifiedName ?? type.FullName ?? type.Name;
            }
            else
            {
                unsupported.Add(constantOwner + " type cannot be inspected");
            }
            var encodedValue = "<unavailable>";
            if (!TryReadProperty(constant, "ObjectValue", out var constantValue))
            {
                unsupported.Add(constantOwner + " value cannot be inspected");
            }
            else if (!TryEncodeInspectableValue(constantValue, out encodedValue))
            {
                unsupported.Add(constantOwner + " value of type " +
                    (constantValue?.GetType().FullName ?? "<null>") + " cannot be fingerprinted");
            }
            else if (inspectedType == typeof(OwControl) &&
                (constantValue is null || constantValue is OwControl))
            {
                encodedValue = "OwControl:marker";
            }
            else if (inspectedType == typeof(OwValue) &&
                (constantValue is null || constantValue is OwValue { json: "" }))
            {
                encodedValue = "OwValue:";
            }
            return new JObject
            {
                ["implementationType"] = constant.GetType().FullName ?? constant.GetType().Name,
                ["type"] = typeName,
                ["value"] = encodedValue,
            };
        }

        private static JArray Ports(IEnumerable<IPort> ports, List<string> unsupported)
        {
            var array = new JArray();
            foreach (var port in ports)
            {
                var value = "";
                if (port.DataType == typeof(OwValue) &&
                    port.TryGetValue<OwValue>(out var owValue))
                {
                    value = owValue?.json ?? "";
                }
                else if (port.DataType != typeof(OwValue) && port.DataType != typeof(OwControl))
                {
                    unsupported.Add("port '" + port.Name + "' of type " +
                        (port.DataType?.FullName ?? "<unknown>"));
                }
                var label = port.DisplayName;
                var tooltip = port.Tooltip;
                if (INodeExtensions.GetNode(port) is OperationNode)
                {
                    // Both are derived from the Registry and the saved child, so
                    // they are no content. Record what the toolkit shows for a
                    // port nobody labels, as every stored fingerprint has it.
                    label = OperationPort.NameOf(port);
                    if (TryReadProperty(port, "DefaultTooltip", out var text) &&
                        text is string defaultTooltip &&
                        defaultTooltip.StartsWith(port.DisplayName, StringComparison.Ordinal))
                    {
                        tooltip = label + defaultTooltip.Substring(port.DisplayName.Length);
                    }
                    else
                    {
                        unsupported.Add("port '" + port.Name + "' default tooltip cannot be inspected");
                    }
                }
                array.Add(CanonicalJson.Serialize(new JObject
                {
                    ["name"] = NullableText(port.Name),
                    ["displayName"] = NullableText(label),
                    ["tooltip"] = NullableText(tooltip),
                    ["direction"] = port.Direction.ToString(),
                    ["dataType"] = port.DataType?.AssemblyQualifiedName ?? "",
                    ["value"] = value,
                    ["implementation"] = PortImplementationState(port, unsupported),
                }));
            }
            return array;
        }

        private static JObject VariableImplementationState(
            IVariable variable,
            List<string> unsupported)
        {
            var owner = "variable '" + (variable.Name ?? "") + "' implementation";
            var source = (object)variable;
            var state = new JObject
            {
                ["implementationType"] = source.GetType().FullName ?? source.GetType().Name,
                ["guid"] = ReflectedValue(source, "Guid", owner, unsupported),
                ["uniqueId"] = ReflectedValue(source, "UniqueId", owner, unsupported),
                ["variableFlags"] = ReflectedValue(source, "VariableFlags", owner, unsupported),
                ["modifiers"] = ReflectedValue(source, "Modifiers", owner, unsupported),
                ["scope"] = ReflectedValue(source, "Scope", owner, unsupported),
                ["showOnInspectorOnly"] = ReflectedValue(source, "ShowOnInspectorOnly", owner, unsupported),
                ["tooltip"] = ReflectedValue(source, "Tooltip", owner, unsupported),
                ["subtitle"] = ReflectedValue(source, "Subtitle", owner, unsupported),
                ["initialization"] = ReflectedConstantState(
                    source, "InitializationModel", owner, unsupported),
            };

            if (TryReadProperty(source, "ParentGroup", out var parentGroup))
            {
                state["parentGroupPresent"] = parentGroup is not null;
                state["parentGroup"] = parentGroup is null
                    ? JValue.CreateNull()
                    : ParentGroupReference(parentGroup, owner, unsupported);
            }
            else
            {
                unsupported.Add(owner + " property 'ParentGroup' cannot be inspected");
                state["parentGroupPresent"] = "<unavailable>";
                state["parentGroup"] = "<unavailable>";
            }
            return state;
        }

        // A variable created without an explicit group is still inserted in
        // GTK's default SectionModel. That container is normal canonical
        // state, not user grouping. Record the parent as data — section vs
        // group, identity and title — while the ordered blackboard tree above
        // is the authoritative serialized grouping/display-order proof.
        private static JToken ParentGroupReference(
            object parentGroup,
            string owner,
            List<string> unsupported)
        {
            var type = parentGroup.GetType();
            var isSection = TypeOrBaseNamed(type, GtkSectionModelTypeName);
            var isGroup = TypeOrBaseNamed(type, GtkGroupModelBaseTypeName);
            if (!isGroup)
            {
                unsupported.Add(owner + " parent group implementation " +
                    (type.FullName ?? type.Name) + " is not the exact GTK group shape");
            }
            var groupOwner = owner + " parent group";
            return new JObject
            {
                ["implementationType"] = type.FullName ?? type.Name,
                ["kind"] = isSection ? "section" : isGroup ? "group" : "unknown",
                ["guid"] = ReflectedValue(parentGroup, "Guid", groupOwner, unsupported),
                ["title"] = ReflectedValue(parentGroup, "Title", groupOwner, unsupported),
            };
        }

        private static string VariableEntry(IVariable variable, List<string> unsupported)
        {
            var json = "";
            if (variable.DataType == typeof(OwValue))
            {
                if (variable.TryGetDefaultValue<OwValue>(out var value))
                {
                    json = value?.json ?? "";
                }
            }
            else
            {
                unsupported.Add("variable '" + (variable.Name ?? "") + "' of type " +
                    (variable.DataType?.FullName ?? "<unknown>"));
            }
            return CanonicalJson.Serialize(new JObject
            {
                ["name"] = variable.Name ?? "",
                ["kind"] = variable.VariableKind.ToString(),
                ["dataType"] = variable.DataType?.AssemblyQualifiedName ?? "",
                ["json"] = json,
                ["implementation"] = VariableImplementationState(variable, unsupported),
            });
        }

        private static string Position(UnityEngine.Vector2 position) =>
            "bits:" + SingleBits(position.x) + "," +
            SingleBits(position.y);
    }
}
