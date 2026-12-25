#nullable enable

// T-W5.1-05 [Edit] tests (SPEC §H9 仕様 2–7): the authoring contract —
// StartNode guards, the §C6 add-candidate filter, node add/delete with
// incident-edge and layout cleanup, parameter writes as entered
// (Missing/explicit-null distinct, clearing → Missing, unparseable →
// OW-WF-001, representable-but-wrong kept), connections kept even when
// v1-invalid with exact-remove disconnect, and the 300 ms live
// validation's debounce + nodeId badge mapping. Everything runs on the
// document-edit layer and detached windows — no graphics device needed.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Search;
using OpWeave.DocumentServices;
using UnityEditor;
using UnityEditor.Experimental.GraphView;
using UnityEngine;
using UnityEngine.TestTools;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyAuthoringTests
    {
        private static readonly Regex IdGrammar =
            new Regex(@"^[A-Za-z][A-Za-z0-9_]{0,63}$");

        // The explicit SPEC §I v1 standard-Operation catalog (37 ids,
        // all version 1), in §I.1–I.4 table order. The live-Registry
        // test cross-checks this table rather than trusting discovery
        // count alone: a missing or extra standard Operation fails.
        private static readonly string[] StandardOperationIds =
        {
            "core.start",
            "core.subworkflow",
            "unity.scene.open",
            "unity.scene.create",
            "unity.scene.save",
            "unity.scene.close",
            "unity.gameobject.create",
            "unity.gameobject.find",
            "unity.gameobject.delete",
            "unity.gameobject.set_parent",
            "unity.transform.set",
            "unity.component.add",
            "unity.component.remove",
            "unity.property.get",
            "unity.property.set",
            "unity.prefab.create_from_gameobject",
            "unity.prefab.instantiate",
            "unity.prefab.apply_overrides",
            "unity.prefab.revert_overrides",
            "unity.prefab.unpack",
            "unity.prefab.create_variant",
            "unity.prefab.open_contents",
            "unity.prefab.save_contents",
            "unity.asset.import",
            "unity.asset.create_folder",
            "unity.asset.create_material",
            "unity.asset.create_scriptable_object",
            "unity.asset.find",
            "unity.asset.move",
            "unity.asset.copy",
            "unity.asset.delete",
            "unity.asset.save_all",
            "unity.script.create_from_template",
            "unity.script.create",
            "unity.script.compile",
            "unity.package.add",
            "unity.package.remove",
        };

        [SetUp]
        public void SetUp()
        {
            LegacyJsonSync.ClearSyncTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            LegacyOperationSearch.ResetSearchTestState();
            LegacyOperationSearch.DefaultLanguage = () => "en";
        }

        [TearDown]
        public void TearDown()
        {
            LegacyJsonSync.ClearSyncTestState();
            LegacyLiveValidation.ResetLiveValidationTestState();
            LegacyRegistryRefresh.ResetRefreshTestState();
            LegacyOperationSearch.ResetSearchTestState();
        }

        // ── Fixtures ─────────────────────────────────────────────────

        private static OperationDescriptor Op0(
            string id, string summary, params PortDescriptor[] inputs) =>
            Op.Define(id, 1)
                .Summary(summary)
                .Build() with
            {
                Inputs = new List<PortDescriptor>(inputs),
                DisplayName = id,
            };

        private static PortDescriptor In(
            string name, string type, bool required = false) =>
            new PortDescriptor(name, type, required, null, string.Empty, null);

        private static PortDescriptor Out(string name, string type) =>
            new PortDescriptor(name, type, false, null, string.Empty, null);

        private static OperationDescriptor WithOut(
            OperationDescriptor descriptor, params PortDescriptor[] outputs) =>
            descriptor with { Outputs = new List<PortDescriptor>(outputs) };

        private static ITypeRegistry Types() =>
            TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    CoreTypeProvider.ProviderId,
                    new CoreTypeProvider(), OperationOrigin.Standard),
            }).Registry;

        private static RegistrySnapshot SnapshotOf(
            params OperationDescriptor[] descriptors)
        {
            var members = new List<RegisteredOperation>();
            var n = 0;
            foreach (var descriptor in descriptors)
            {
                var origin = descriptor.Id.StartsWith(
                    "custom.", StringComparison.Ordinal)
                    ? OperationOrigin.Custom
                    : OperationOrigin.Standard;
                members.Add(new RegisteredOperation(
                    descriptor,
                    origin,
                    origin == OperationOrigin.Standard
                        ? "OpWeave.Operations"
                        : "OpWeave.Custom",
                    null,
                    DescriptorHash.Compute(descriptor),
                    new string((char)('a' + n++ % 26), 64))
                {
                    // The D3 phase refuses a snapshot entry that carries
                    // no implementation instance; the fixture Operations
                    // need a no-op one — every diagnostic the tests
                    // assert comes from the phases, never ValidateStatic.
                    Implementation = new NoopOperation(descriptor),
                });
            }
            return new RegistrySnapshot(
                "reg_legacyauthoring",
                new string('e', 64),
                members,
                Types(),
                Array.Empty<RegistryChange>(),
                Array.Empty<TypeRegistryFailure>());
        }

        private static WorkflowDocument Doc(
            List<NodeData>? nodes = null,
            List<ControlEdge>? controlEdges = null,
            List<DataEdge>? dataEdges = null,
            List<InputBinding>? inputBindings = null,
            List<WorkflowInput>? inputs = null,
            List<WorkflowOutput>? outputs = null,
            Dictionary<string, LayoutNodePosition>? positions = null)
        {
            var nodeList = nodes ?? new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            };
            return WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.authoring",
                Nodes = nodeList,
                ControlEdges = controlEdges ?? new List<ControlEdge>(),
                DataEdges = dataEdges ?? new List<DataEdge>(),
                Inputs = inputs,
                InputBindings = inputBindings,
                Outputs = outputs,
                Layout = positions is null
                    ? null
                    : new LayoutInfo(positions, new List<LayoutNote>()),
            }).Value!;
        }

        // The deferred live-validation pass the tests drive directly —
        // the same entry point the window's debounce fires on, run
        // against an explicit snapshot.
        private static IReadOnlyList<Diagnostic> Compile(
            WorkflowDocument document, RegistrySnapshot snapshot)
        {
            LegacyJsonSync.RegistrySnapshotSource = () => snapshot;
            Assert.IsTrue(LegacyLiveValidation.PolicyEnvironmentOk(),
                "the runner host must be installed in this domain");
            var state = new LegacyLiveValidation.Debounce();
            IReadOnlyList<Diagnostic>? got = null;
            LegacyLiveValidation.ValidateNow(
                state, document, diagnostics => got = diagnostics);
            Assert.IsNotNull(got, "the validation pass never delivered");
            return got!;
        }

        private static List<string> CodesFor(
            IReadOnlyList<Diagnostic> diagnostics, string nodeId)
        {
            var codes = new List<string>();
            foreach (var diagnostic in diagnostics)
            {
                if (string.Equals(
                    diagnostic.NodeId, nodeId, StringComparison.Ordinal))
                {
                    codes.Add(diagnostic.Code);
                }
            }
            return codes;
        }

        // A compile-ready snapshot entry's implementation: static
        // validation calls ValidateStatic through this slot, and the
        // fixture Operations declare no node-level findings. The
        // lifecycle members never run in these tests.
        private sealed class NoopOperation : IOperation
        {
            internal NoopOperation(OperationDescriptor descriptor) =>
                Descriptor = descriptor;

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Execute(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Poll(StepContext ctx) =>
                throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        // A compact external-style TypeProvider/Codec fixture: the editor
        // lane must treat it as Descriptor/type metadata, not as an
        // operation-specific GUI case.
        private sealed class PointCodec : IValueCodec
        {
            public IReadOnlyList<Diagnostic> Validate(
                JsonValue value, PortConstraints? constraints)
            {
                var token = value.ToToken();
                if (token is not JObject obj ||
                    obj["x"] is not { Type: JTokenType.Integer or JTokenType.Float } ||
                    obj["y"] is not { Type: JTokenType.Integer or JTokenType.Float })
                {
                    return new[]
                    {
                        ErrorCodes.Create(
                            ErrorCodes.OW_TYPE_003,
                            "Value is not a point object with numeric x and y."),
                    };
                }
                return Array.Empty<Diagnostic>();
            }

            public JsonValue Normalize(JsonValue value) => value;
        }

        private sealed class PointTypeProvider : ITypeProvider
        {
            public IEnumerable<TypeDefinition> GetTypes()
            {
                yield return new TypeDefinition(
                    "acme.Point", TypeKind.Value, 0, Array.Empty<string>(),
                    null, "external point fixture", new PointCodec());
            }
        }

        private static ITypeRegistry TypesWithPoint()
        {
            var build = TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    CoreTypeProvider.ProviderId,
                    new CoreTypeProvider(), OperationOrigin.Standard),
                new TypeProviderCandidate(
                    "acme", new PointTypeProvider(), OperationOrigin.Custom),
            });
            Assert.AreEqual(0, build.Failures.Count,
                "the external point fixture must build");
            return build.Registry;
        }

        // ── §H9 仕様 2: StartNode guards ──────────────────────────────

        [Test]
        public void AddCandidates_HidesStart_WhenDocumentHasOne()
        {
            var snapshot = SnapshotOf(
                Op0("core.start", "Workflow entry."),
                Op0("test.work", "Work."));
            LegacyJsonSync.RegistrySnapshotSource = () => snapshot;

            var withStart = Doc();
            var page = LegacyOperationSearch.AddCandidates(
                new OperationSearchRequest(), withStart);
            Assert.IsTrue(page.Ok);
            foreach (var item in page.Value!.Items)
            {
                Assert.AreNotEqual(
                    "core.start", item.Operation.Descriptor.Id,
                    "a document with a start node offers no second one");
            }

            var withoutStart = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            });
            var open = LegacyOperationSearch.AddCandidates(
                new OperationSearchRequest(), withoutStart);
            Assert.IsTrue(open.Ok);
            var found = false;
            foreach (var item in open.Value!.Items)
            {
                if (item.Operation.Descriptor.Id == "core.start")
                {
                    found = true;
                }
            }
            Assert.IsTrue(found,
                "a document missing core.start offers it in the candidates");
        }

        [Test]
        public void AddCandidates_SearchKeepsOriginAndFiltersByQuery()
        {
            var snapshot = SnapshotOf(
                Op0("core.start", "Workflow entry."),
                Op0("test.work", "Do the work."),
                Op0("custom.thing", "A custom op."));
            LegacyJsonSync.RegistrySnapshotSource = () => snapshot;

            var page = LegacyOperationSearch.AddCandidates(
                new OperationSearchRequest { Query = "work" }, Doc());
            Assert.IsTrue(page.Ok);
            Assert.GreaterOrEqual(page.Value!.Items.Count, 1);
            OperationOrigin? origin = null;
            foreach (var item in page.Value.Items)
            {
                if (item.Operation.Descriptor.Id == "test.work")
                {
                    origin = item.Operation.Origin;
                }
            }
            Assert.AreEqual(OperationOrigin.Standard, origin,
                "each candidate carries its registration origin for display");
        }

        [Test]
        public void DeleteNodes_SoleStart_IsSkipped_NotDeleted()
        {
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "only", Operation = "core.start", Version = 1 },
            });
            var result = LegacyDocumentEdits.DeleteNodes(doc, new[] { "only" });
            Assert.IsFalse(result.Applied);
            Assert.AreEqual(1, doc.Nodes.Count,
                "the document's only core.start survives the delete");
            CollectionAssert.AreEquivalent(
                new[] { "only" }, result.SkippedStartIds);
        }

        [Test]
        public void DeleteNodes_ExtraStart_IsRemoved()
        {
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "a", Operation = "core.start", Version = 1 },
                new NodeData { Id = "b", Operation = "core.start", Version = 1 },
            });
            var result = LegacyDocumentEdits.DeleteNodes(doc, new[] { "a" });
            Assert.IsTrue(result.Applied);
            Assert.AreEqual(1, result.Document!.Nodes.Count);
            Assert.AreEqual("b", result.Document.Nodes[0].Id);
            Assert.IsEmpty(result.SkippedStartIds);
        }

        // ── §H9 仕様 4: node add/delete ───────────────────────────────

        [Test]
        public void NewNodeId_MatchesGrammarAndIsUnique()
        {
            var doc = Doc();
            for (var i = 0; i < 8; i++)
            {
                var id = LegacyDocumentEdits.NewNodeId(doc);
                Assert.IsTrue(IdGrammar.IsMatch(id),
                    "generated id inside §A4 grammar: " + id);
                foreach (var node in doc.Nodes)
                {
                    Assert.AreNotEqual(node.Id, id);
                }
            }
        }

        [Test]
        public void AddNode_AppendsNodeAndLayoutPosition()
        {
            var doc = Doc();
            var result = LegacyDocumentEdits.AddNode(
                doc, "test.work", 1, "added", 120.5, -30.0);
            Assert.IsTrue(result.Applied);
            var added = result.Document!;
            Assert.AreEqual(3, added.Nodes.Count);
            Assert.AreEqual(
                "added", added.Nodes[added.Nodes.Count - 1].Id);
            Assert.IsTrue(added.Layout!.Nodes.ContainsKey("added"),
                "the position lands in layout.nodes (§A8)");
            Assert.AreEqual(120.5, added.Layout.Nodes["added"].X);
            Assert.AreEqual(-30.0, added.Layout.Nodes["added"].Y);
            // The source document is untouched — edits never mutate.
            Assert.AreEqual(2, doc.Nodes.Count);
        }

        [Test]
        public void SetNodePositions_MultiMove_KeepsCanonicalAndLayoutNotes()
        {
            var source = Doc(positions: new Dictionary<string, LayoutNodePosition>
            {
                ["start"] = new LayoutNodePosition(0, 0),
                ["work"] = new LayoutNodePosition(200, 0),
            });
            var data = WorkflowDocumentSession.ToData(source);
            data.Layout = new LayoutInfo(
                data.Layout!.Nodes,
                new List<LayoutNote> { new LayoutNote("n1", 5, 6, "keep") });
            source = WorkflowDocument.Create(data).Value!;
            var canonicalBefore = source.Canonical.CanonicalText;
            var ownedBefore = WorkflowDocumentFile.GuiOwnedHash(source);

            var result = LegacyDocumentEdits.SetNodePositions(
                source,
                new Dictionary<string, LayoutNodePosition>
                {
                    ["start"] = new LayoutNodePosition(10, 20),
                    ["work"] = new LayoutNodePosition(230, 140),
                    ["ghost"] = new LayoutNodePosition(999, 999),
                });

            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(10, after.Layout!.Nodes["start"].X);
            Assert.AreEqual(20, after.Layout.Nodes["start"].Y);
            Assert.AreEqual(230, after.Layout.Nodes["work"].X);
            Assert.AreEqual(140, after.Layout.Nodes["work"].Y);
            Assert.IsFalse(after.Layout.Nodes.ContainsKey("ghost"),
                "an unknown node id is never materialized into layout.nodes");
            Assert.AreEqual(1, after.Layout.Notes.Count);
            Assert.AreEqual("keep", after.Layout.Notes[0].Text,
                "unrelated layout.notes content rides the edit unchanged");
            Assert.AreEqual(canonicalBefore, after.Canonical.CanonicalText,
                "a layout-only edit leaves canonical execution content unchanged");
            Assert.AreNotEqual(ownedBefore, WorkflowDocumentFile.GuiOwnedHash(after),
                "the GUI-owned hash does observe the layout change");
            Assert.AreEqual(200, source.Layout!.Nodes["work"].X,
                "the immutable source document is unchanged");
        }

        [Test]
        public void SetNodePositions_NoEffectiveChange_IsNotAnEdit()
        {
            var positioned = Doc(positions: new Dictionary<string, LayoutNodePosition>
            {
                ["work"] = new LayoutNodePosition(200, 0),
            });
            var same = LegacyDocumentEdits.SetNodePositions(
                positioned,
                new Dictionary<string, LayoutNodePosition>
                {
                    ["work"] = new LayoutNodePosition(200, 0),
                });
            Assert.IsFalse(same.Applied,
                "the same final position is a no-op, not a document edit");

            var absent = Doc();
            var absentResult = LegacyDocumentEdits.SetNodePositions(
                absent,
                new Dictionary<string, LayoutNodePosition>
                {
                    ["work"] = new LayoutNodePosition(0, 0),
                });
            Assert.IsFalse(absentResult.Applied,
                "a node already rendering at the origin does not materialize absent layout");
            Assert.IsNull(absent.Layout);

            var nullData = WorkflowDocumentSession.ToData(absent);
            nullData.LayoutPresence = MemberPresence.Null;
            var explicitNull = WorkflowDocument.Create(nullData).Value!;
            var nullResult = LegacyDocumentEdits.SetNodePositions(
                explicitNull,
                new Dictionary<string, LayoutNodePosition>
                {
                    ["work"] = new LayoutNodePosition(0, 0),
                });
            Assert.IsFalse(nullResult.Applied);
            Assert.AreEqual(MemberPresence.Null, explicitNull.LayoutPresence,
                "the explicit-null distinction survives the refused no-op");

            var emptyData = WorkflowDocumentSession.ToData(absent);
            emptyData.LayoutPresence = MemberPresence.Present;
            emptyData.Layout = new LayoutInfo(
                new Dictionary<string, LayoutNodePosition>(),
                new List<LayoutNote>());
            var empty = WorkflowDocument.Create(emptyData).Value!;
            var emptyResult = LegacyDocumentEdits.SetNodePositions(
                empty,
                new Dictionary<string, LayoutNodePosition>
                {
                    ["work"] = new LayoutNodePosition(0, 0),
                });
            Assert.IsFalse(emptyResult.Applied);
            Assert.AreEqual(MemberPresence.Present, empty.LayoutPresence,
                "the explicit-empty distinction survives the refused no-op");
        }

        [Test]
        public void DeleteNodes_RemovesIncidents_KeepsDanglingBindings()
        {
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "dead", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "live", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "dead"),
                    new ControlEdge("dead", "live"),
                    new ControlEdge("start", "live"),
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(new PortRef("dead", "out"), new PortRef("live", "in")),
                    new DataEdge(new PortRef("live", "out"), new PortRef("dead", "in")),
                },
                inputs: new List<WorkflowInput>
                {
                    new WorkflowInput("seed", "core.String", false),
                },
                inputBindings: new List<InputBinding>
                {
                    new InputBinding("seed", new PortRef("dead", "in")),
                },
                outputs: new List<WorkflowOutput>
                {
                    new WorkflowOutput("final", new PortRef("dead", "out")),
                },
                positions: new Dictionary<string, LayoutNodePosition>
                {
                    ["dead"] = new LayoutNodePosition(10, 20),
                    ["live"] = new LayoutNodePosition(30, 40),
                });
            var result = LegacyDocumentEdits.DeleteNodes(doc, new[] { "dead" });
            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(2, after.Nodes.Count);
            Assert.AreEqual(1, after.ControlEdges.Count,
                "both incident control edges went; start→live stays");
            Assert.AreEqual("live", after.ControlEdges[0].To);
            Assert.AreEqual(0, after.DataEdges.Count,
                "both incident data edges went");
            Assert.IsFalse(after.Layout!.Nodes.ContainsKey("dead"),
                "the layout entry went with the node");
            Assert.IsTrue(after.Layout.Nodes.ContainsKey("live"));
            // Dangling inputBindings/outputs are KEPT — OW-VAL-011's
            // business, never a silent delete (§H9 仕様 4).
            Assert.AreEqual(1, after.InputBindings.Count);
            Assert.AreEqual(1, after.Outputs.Count);
        }

        [Test]
        public void DeleteElements_NodeAndEdge_AreOneAtomicEdit()
        {
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                    new ControlEdge("start", "b"),
                });
            var result = LegacyDocumentEdits.DeleteElements(
                doc,
                new[] { "a" },
                new[]
                {
                    new LegacyEdgeRef(
                        control: true, "start", "next", "b", ""),
                });
            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(2, after.Nodes.Count);
            Assert.AreEqual(0, after.ControlEdges.Count,
                "the named edge and the deleted node's incidents both went");
        }

        // ── §H9 仕様 5: parameters ────────────────────────────────────

        [Test]
        public void SetParameter_WritesTokenAsEntered_NoNormalize()
        {
            var doc = Doc();
            var token = JToken.Parse("{ \"x\": 1.5000, \"y\": [true, null] }");
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "cfg", token);
            Assert.IsTrue(result.Applied);
            var written = result.Document!.Nodes[1].Parameters["cfg"];
            Assert.AreEqual(
                token.ToString(Newtonsoft.Json.Formatting.None),
                written.ToToken().ToString(Newtonsoft.Json.Formatting.None),
                "the JsonValue lands exactly as entered");
        }

        [Test]
        public void SetParameter_ExplicitNull_IsWritten_NeverConfusedWithMissing()
        {
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", JValue.CreateNull());
            Assert.IsTrue(result.Applied);
            var node = result.Document!.Nodes[1];
            Assert.IsTrue(node.Parameters.ContainsKey("name"),
                "explicit null is a present member, not Missing");
            Assert.AreEqual(
                JTokenType.Null, node.Parameters["name"].ToToken().Type);
        }

        [Test]
        public void ClearParameter_ReturnsMissing_WithoutDeletingParentMember()
        {
            // §H9 仕様 5's clear gesture removes the port's parameter —
            // nothing else. When the value written into an absent member
            // is cleared again, the object the earlier write created is
            // therefore explicit-empty. Clear is not an undo of the
            // earlier Set edit, and presence is document content (§A2/OD-08).
            var doc = Doc();
            var set = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", new JValue("v"));
            var cleared = LegacyDocumentEdits.ClearParameter(
                set.Document!, "work", "name");
            Assert.IsTrue(cleared.Applied);
            var node = cleared.Document!.Nodes[1];
            Assert.IsFalse(node.Parameters.ContainsKey("name"),
                "the member is gone — the port is Missing again");
            Assert.AreEqual(
                MemberPresence.Present,
                node.ParametersPresence);
            Assert.AreEqual(0, node.Parameters.Count,
                "the remaining parent state is the explicit empty object");
        }

        [Test]
        public void ClearParameter_ExistingEmptyParent_SurvivesSetThenClear()
        {
            // Regression for the OD-08 presence contract: a document that
            // already carried "parameters": {} must not lose that member
            // merely because a temporary key was written and cleared.
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData
                {
                    Id = "work",
                    Operation = "test.work",
                    Version = 1,
                    Parameters = new Dictionary<string, JToken>(StringComparer.Ordinal),
                    ParametersPresence = MemberPresence.Present,
                },
            });
            var set = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", new JValue("v"));
            Assert.IsTrue(set.Applied);
            var cleared = LegacyDocumentEdits.ClearParameter(
                set.Document!, "work", "name");

            Assert.IsTrue(cleared.Applied);
            var node = cleared.Document!.Nodes[1];
            Assert.AreEqual(MemberPresence.Present, node.ParametersPresence);
            Assert.AreEqual(0, node.Parameters.Count);
            var written = WorkflowSerializer.Write(cleared.Document);
            StringAssert.Contains("\"parameters\": {}", written,
                "the originally explicit empty object round-trips through the edits");
            var reread = WorkflowSerializer.Read(written);
            Assert.IsTrue(reread.Ok, string.Join(";", reread.Diagnostics));
            Assert.AreEqual(
                MemberPresence.Present,
                reread.Value!.Nodes[1].ParametersPresence);
        }

        [Test]
        public void ClearParameter_LastKeyOfExistingObject_LeavesExplicitEmptyObject()
        {
            // Clearing the sole key of a non-empty object empties that
            // object; it does not also delete the parent member. The
            // member's explicit-empty state is exactly what §A2/OD-08
            // requires the persistence layer to distinguish.
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData
                {
                    Id = "work",
                    Operation = "test.work",
                    Version = 1,
                    Parameters = new Dictionary<string, JToken>(StringComparer.Ordinal)
                    {
                        ["name"] = new JValue("v"),
                    },
                    ParametersPresence = MemberPresence.Present,
                },
            });
            var cleared = LegacyDocumentEdits.ClearParameter(doc, "work", "name");

            Assert.IsTrue(cleared.Applied);
            var node = cleared.Document!.Nodes[1];
            Assert.IsFalse(node.Parameters.ContainsKey("name"));
            Assert.AreEqual(MemberPresence.Present, node.ParametersPresence);
            Assert.AreEqual(0, node.Parameters.Count);
            StringAssert.Contains(
                "\"parameters\": {}",
                WorkflowSerializer.Write(cleared.Document));
        }

        [Test]
        public void TryParseValueText_Unparseable_ProducesOwWf001()
        {
            var ok = LegacyDocumentEdits.TryParseValueText(
                "work", "cfg", "{ not json", out var token, out var error);
            Assert.IsFalse(ok);
            Assert.IsNull(token);
            Assert.IsNotNull(error);
            Assert.AreEqual("OW-WF-001", error!.Code,
                "the SG-02 mapping lands exactly once");
            Assert.AreEqual("work", error.NodeId);
            Assert.AreEqual("cfg", error.Port);
        }

        [Test]
        public void TryParseValueText_ExplicitNull_ParsesToNullToken()
        {
            var ok = LegacyDocumentEdits.TryParseValueText(
                "work", "cfg", " null ", out var token, out _);
            Assert.IsTrue(ok);
            Assert.AreEqual(JTokenType.Null, token!.Type);
        }

        [Test]
        public void SetParameter_Unrepresentable_LeavesDocumentUnchanged()
        {
            // A NaN cannot be a document value — the edit is refused and
            // the document stays untouched (§H9 仕様 5, SG-02).
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "cfg", new JValue(double.NaN));
            Assert.IsFalse(result.Applied);
            Assert.IsNull(result.Document);
            Assert.AreEqual(1, result.Diagnostics.Count);
            Assert.AreEqual("OW-WF-001", result.Diagnostics[0].Code);
            Assert.IsFalse(doc.Nodes[1].Parameters.ContainsKey("cfg"));
        }

        // The edit gate is the reader that guards the file: Create
        // accepts these documents, WorkflowSerializer.Read does not —
        // written, they would save as a file that no longer loads.

        [Test]
        public void SetParameter_DollarPrefixedMember_IsRefused_DocumentUnchanged()
        {
            // §A5: a "$"-prefixed key inside parameters is reserved —
            // OW-WF-006 (§H9 仕様 5: refused, document unchanged).
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "cfg", JToken.Parse("{\"$expr\": 1}"));
            Assert.IsFalse(result.Applied);
            Assert.IsNull(result.Document);
            CollectionAssert.Contains(
                result.Diagnostics.Select(d => d.Code).ToList(), "OW-WF-006");
            Assert.IsFalse(doc.Nodes[1].Parameters.ContainsKey("cfg"),
                "the refused edit left the document unchanged");
        }

        [Test]
        public void SetParameter_OversizedString_IsRefused_DocumentUnchanged()
        {
            // SPEC §0.6 SG-13: one string parameter holds at most 64 KiB
            // of UTF-8; a longer one is OW-WF-008. A string at the bound
            // is kept.
            var doc = Doc();
            var over = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", new JValue(new string('a', 64 * 1024 + 1)));
            Assert.IsFalse(over.Applied);
            Assert.IsNull(over.Document);
            CollectionAssert.Contains(
                over.Diagnostics.Select(d => d.Code).ToList(), "OW-WF-008");
            Assert.IsFalse(doc.Nodes[1].Parameters.ContainsKey("name"));

            var atBound = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", new JValue(new string('a', 64 * 1024)));
            Assert.IsTrue(atBound.Applied, "a string at the bound is kept");
        }

        [Test]
        public void AddNode_PastNodeLimit_IsRefused_DocumentUnchanged()
        {
            // SPEC §0.6 SG-13: a document holds at most 200 nodes; the
            // reader refuses the 201st (OW-WF-008).
            var nodes = new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
            };
            for (var i = 1; i < 200; i++)
            {
                nodes.Add(new NodeData
                {
                    Id = "w" + i, Operation = "test.work", Version = 1,
                });
            }
            var doc = Doc(nodes: nodes);
            var result = LegacyDocumentEdits.AddNode(
                doc, "test.work", 1, "extra", 0, 0);
            Assert.IsFalse(result.Applied);
            Assert.IsNull(result.Document);
            CollectionAssert.Contains(
                result.Diagnostics.Select(d => d.Code).ToList(), "OW-WF-008");
            Assert.AreEqual(200, doc.Nodes.Count);
        }

        [Test]
        public void ParameterEdits_MissingNode_AreRefused_WithOwVal011()
        {
            // A parameter edit addressed at a node the document does not
            // carry is refused with a diagnostic, never a silent no-op.
            var doc = Doc();
            var set = LegacyDocumentEdits.SetParameter(
                doc, "ghost", "cfg", new JValue(1));
            var clear = LegacyDocumentEdits.ClearParameter(
                doc, "ghost", "cfg");
            foreach (var result in new[] { set, clear })
            {
                Assert.IsFalse(result.Applied);
                Assert.IsNull(result.Document);
                Assert.AreEqual(1, result.Diagnostics.Count);
                Assert.AreEqual("OW-VAL-011", result.Diagnostics[0].Code);
                Assert.AreEqual("ghost", result.Diagnostics[0].NodeId);
                Assert.AreEqual("cfg", result.Diagnostics[0].Port);
            }
        }

        [Test]
        public void SetParameter_OnBoundPort_IsKept()
        {
            // A parameter written where a data edge lands is kept — the
            // supply conflict is validation's OW-VAL-006 to show
            // (§H9 仕様 5), never a silent refusal or replacement.
            var doc = Doc(
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(
                        new PortRef("start", "out"), new PortRef("work", "in")),
                });
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "in", new JValue(5));
            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(1, after.DataEdges.Count,
                "the edge stays");
            Assert.AreEqual(5,
                after.Nodes[1].Parameters["in"].ToToken().Value<int>());
        }

        // ── §H9 仕様 6: connections ───────────────────────────────────

        [Test]
        public void ConnectControl_AndData_AppendEdges()
        {
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                new NodeData { Id = "b", Operation = "test.work", Version = 1 },
            });
            var c = LegacyDocumentEdits.ConnectControl(doc, "start", "next", "a");
            Assert.IsTrue(c.Applied);
            Assert.AreEqual(1, c.Document!.ControlEdges.Count);
            Assert.AreEqual("a", c.Document.ControlEdges[0].To);

            var d = LegacyDocumentEdits.ConnectData(
                c.Document, "a", "result", "b", "in");
            Assert.IsTrue(d.Applied);
            Assert.AreEqual(1, d.Document!.DataEdges.Count);
            Assert.AreEqual("b", d.Document.DataEdges[0].To.Node);
            Assert.AreEqual("in", d.Document.DataEdges[0].To.Port);
        }

        [Test]
        public void RemoveEdges_RemovesExactlyTheNamedEdge()
        {
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                    new ControlEdge("start", "b"),
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "x")),
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "y")),
                });
            var result = LegacyDocumentEdits.RemoveEdges(doc, new[]
            {
                new LegacyEdgeRef(true, "start", "next", "a", ""),
                new LegacyEdgeRef(false, "a", "r", "b", "x"),
            });
            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(1, after.ControlEdges.Count);
            Assert.AreEqual("b", after.ControlEdges[0].To);
            Assert.AreEqual(1, after.DataEdges.Count);
            Assert.AreEqual("y", after.DataEdges[0].To.Port);
        }

        [Test]
        public void Connect_V1Invalid_IsStillKept()
        {
            // A real merge — a second edge into one control input from a
            // DIFFERENT source: the in-degree-2 shape D5 flags with
            // OW-VAL-004 is representable → created and kept.
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                });
            var merged = LegacyDocumentEdits.ConnectControl(
                doc, "b", "next", "a");
            Assert.IsTrue(merged.Applied,
                "a representable-but-v1-invalid merge edge is created and kept");
            var edges = merged.Document!.ControlEdges;
            Assert.AreEqual(2, edges.Count);
            Assert.AreEqual("b", edges[1].From);
            Assert.AreEqual("a", edges[1].To);
        }

        [Test]
        public void ConnectControl_IdenticalEdge_IsRefused_DocumentUnchanged()
        {
            // §H9 仕様 6, §A4/D2: the same (from, fromPort, to) edge
            // again is the OW-WF-004 duplicate — refused, the document
            // stays unchanged.
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                });
            var dup = LegacyDocumentEdits.ConnectControl(
                doc, "start", "next", "a");
            Assert.IsFalse(dup.Applied,
                "an identical control edge must not be added twice");
            Assert.IsNull(dup.Document);
            Assert.AreEqual(1, dup.Diagnostics.Count);
            Assert.AreEqual("OW-WF-004", dup.Diagnostics[0].Code);
            Assert.AreEqual(1, doc.ControlEdges.Count,
                "the rejected edit left the document unchanged");
        }

        [Test]
        public void ConnectData_IdenticalEdge_IsRefused_DocumentUnchanged()
        {
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "c", Operation = "test.work", Version = 1 },
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "x")),
                });
            var dup = LegacyDocumentEdits.ConnectData(doc, "a", "r", "b", "x");
            Assert.IsFalse(dup.Applied,
                "an identical data edge must not be added twice");
            Assert.IsNull(dup.Document);
            Assert.AreEqual(1, dup.Diagnostics.Count);
            Assert.AreEqual("OW-WF-004", dup.Diagnostics[0].Code);
            Assert.AreEqual(1, doc.DataEdges.Count);

            // A second edge from a DIFFERENT source is the OW-VAL-006
            // merge case — representable, created and kept.
            var merged = LegacyDocumentEdits.ConnectData(
                doc, "c", "r", "b", "x");
            Assert.IsTrue(merged.Applied);
            Assert.AreEqual(2, merged.Document!.DataEdges.Count);
        }

        [Test]
        public void RemoveEdges_OneOfTwoIdentical_RemovesExactlyOne()
        {
            // Identical members only arrive through a file — Create does
            // not dedupe (they are the D2 pass's OW-WF-004 finding).
            // Removing the named edge once must drop exactly one copy —
            // never every identical member.
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "a"),
                    new ControlEdge("start", "a"),
                    new ControlEdge("start", "b"),
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "x")),
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "x")),
                    new DataEdge(new PortRef("a", "r"), new PortRef("b", "y")),
                });
            var result = LegacyDocumentEdits.RemoveEdges(doc, new[]
            {
                new LegacyEdgeRef(true, "start", "next", "a", ""),
                new LegacyEdgeRef(false, "a", "r", "b", "x"),
            });
            Assert.IsTrue(result.Applied);
            var after = result.Document!;
            Assert.AreEqual(2, after.ControlEdges.Count,
                "one identical copy removed, the other kept");
            Assert.AreEqual("a", after.ControlEdges[0].To);
            Assert.AreEqual("b", after.ControlEdges[1].To);
            Assert.AreEqual(2, after.DataEdges.Count,
                "one identical copy removed, the other kept");
            Assert.AreEqual("x", after.DataEdges[0].To.Port);
            Assert.AreEqual("y", after.DataEdges[1].To.Port);
        }

        // ── §H9 仕様 6/構成 2: the view's port model ──────────────────

        [Test]
        public void View_EveryPort_IsMultiCapacity()
        {
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                Op0("test.work", "Work.", In("in", "core.Int")));
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(Doc(), snapshot);
                var multi = 0;
                var total = 0;
                foreach (var port in view.ports)
                {
                    total++;
                    if (port.capacity == Port.Capacity.Multi)
                    {
                        multi++;
                    }
                }
                Assert.Greater(total, 0);
                Assert.AreEqual(total, multi,
                    "GraphView's Single-capacity replacement must be unreachable");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void View_CompatiblePorts_FilterKindDirectionBoundary()
        {
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                WithOut(
                    Op0("test.work", "Work.", In("in", "core.Int")),
                    Out("result", "core.Int")));
            var doc = Doc(
                inputs: new List<WorkflowInput>
                {
                    new WorkflowInput("seed", "core.String", false),
                });
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(doc, snapshot);
                var controlOut = FindPort(view, "start", Direction.Output,
                    LegacyGraphView.PortKind.Control, "next");
                var dataOut = FindPort(view, "work", Direction.Output,
                    LegacyGraphView.PortKind.Data, "result");
                Assert.IsNotNull(controlOut);
                Assert.IsNotNull(dataOut);

                foreach (var port in view.GetCompatiblePorts(controlOut!, null!))
                {
                    var tag = (LegacyGraphView.PortTag)port.userData!;
                    Assert.AreEqual(LegacyGraphView.PortKind.Control, tag.Kind,
                        "a control output pairs only with control inputs");
                    Assert.AreEqual(Direction.Input, port.direction);
                    Assert.IsFalse(tag.Boundary,
                        "boundary ports are never pairable (§H9 仕様 11)");
                }
                foreach (var port in view.GetCompatiblePorts(dataOut!, null!))
                {
                    var tag = (LegacyGraphView.PortTag)port.userData!;
                    Assert.AreEqual(LegacyGraphView.PortKind.Data, tag.Kind);
                    Assert.AreEqual(Direction.Input, port.direction);
                    Assert.IsFalse(tag.Boundary);
                }
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        // The §C1 control input is always named "in" and shares the
        // inputContainer with declared data inputs — the member kind is
        // part of the lookup so a name query cannot match the wrong
        // port family.
        private static Port? FindPort(
            LegacyGraphView view, string nodeId, Direction direction,
            LegacyGraphView.PortKind kind, string name)
        {
            var element = view.ElementFor(nodeId);
            if (element is null)
            {
                return null;
            }
            foreach (var port in PortsOf(element, direction))
            {
                if (port.portName == name &&
                    port.userData is LegacyGraphView.PortTag tag &&
                    tag.Kind == kind)
                {
                    return port;
                }
            }
            return null;
        }

        private static IEnumerable<Port> PortsOf(
            LegacyGraphView.LegacyGraphNode element, Direction direction)
        {
            var container = direction == Direction.Input
                ? element.inputContainer
                : element.outputContainer;
            foreach (var child in container.Children())
            {
                if (child is Port port)
                {
                    yield return port;
                }
            }
        }

        // ── §H9 仕様 7: debounce + badge mapping ─────────────────────

        [Test]
        public void Debounce_RunsOnce_AfterQuietWindow()
        {
            var now = 0.0;
            Action? deferred = null;
            LegacyLiveValidation.Clock = () => now;
            LegacyLiveValidation.Schedule = (_, action) => deferred = action;

            var state = new LegacyLiveValidation.Debounce();
            var delivered = 0;
            LegacyLiveValidation.OnDocumentChanged(state, () => delivered++);
            Assert.IsNotNull(deferred, "a change arms the deferred pass");

            // A second change inside the window re-arms — no double pass.
            now += 0.1;
            LegacyLiveValidation.OnDocumentChanged(state, () => delivered++);
            deferred!();
            Assert.AreEqual(0, delivered,
                "inside the quiet window the poke re-arms instead of firing");
            Assert.IsNotNull(deferred, "the re-arm queues a new poke");

            now += 0.3;
            deferred!();
            Assert.AreEqual(1, delivered,
                "300 ms after the LAST change the deferred pass runs once");
        }

        [Test]
        public void SplitByNode_MapsByNodeId_RestToList()
        {
            var doc = Doc();
            var diagnostics = new List<Diagnostic>
            {
                ErrorCodes.Create(
                    ErrorCodes.OW_VAL_001, "start count", nodeId: "start"),
                ErrorCodes.Create(
                    ErrorCodes.OW_VAL_011, "dangling", nodeId: "ghost"),
                ErrorCodes.Create(
                    ErrorCodes.OW_WF_003, "structural"),
            };
            var byNode = new Dictionary<string, IReadOnlyList<Diagnostic>>();
            var unmapped = new List<Diagnostic>();
            LegacyLiveValidation.SplitByNode(
                doc, diagnostics, byNode, unmapped);
            Assert.AreEqual(1, byNode.Count);
            Assert.IsTrue(byNode.ContainsKey("start"));
            Assert.AreEqual(2, unmapped.Count,
                "an unknown node id and a node-less diagnostic land in the list");
        }

        [Test]
        public void ValidateNow_ZeroStart_ReportsOwVal001()
        {
            var snapshot = SnapshotOf(Op0("core.start", "Start."));
            LegacyJsonSync.RegistrySnapshotSource = () => snapshot;
            // The production policy environment — the adapter bootstrap's
            // installed runner host; internal to UnityAdapter so the test
            // probes it through the assembly's own helper instead of
            // naming the type.
            Assert.IsTrue(LegacyLiveValidation.PolicyEnvironmentOk(),
                "the runner host must be installed in this domain");
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            });
            var state = new LegacyLiveValidation.Debounce();
            IReadOnlyList<Diagnostic>? got = null;
            LegacyLiveValidation.ValidateNow(
                state, doc, diagnostics => got = diagnostics);
            Assert.IsNotNull(got);
            var codes = new List<string>();
            foreach (var diagnostic in got!)
            {
                codes.Add(diagnostic.Code);
            }
            CollectionAssert.Contains(codes, "OW-VAL-001",
                "a zero-start document validates with OW-VAL-001 — " +
                "never auto-repaired");
        }

        [Test]
        public void ValidateNow_UnavailableEnvironment_KeepsLastVerdicts()
        {
            LegacyLiveValidation.SetPolicyEnvironmentUnavailable();
            var state = new LegacyLiveValidation.Debounce();
            var delivered = 0;
            LegacyLiveValidation.ValidateNow(
                state, Doc(), _ => delivered++);
            Assert.AreEqual(0, delivered,
                "no environment → the last verdicts stay (GraphLiveValidation's rule)");
        }

        // ── §H9 仕様 7: the view's badge surface ─────────────────────

        [Test]
        public void View_SetDiagnostics_ShowsBadge_AndSurvivesRebuild()
        {
            var doc = Doc();
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(doc, null);
                var diagnostics = new List<Diagnostic>
                {
                    ErrorCodes.Create(
                        ErrorCodes.OW_VAL_004, "too many inputs",
                        nodeId: "work"),
                };
                var byNode = new Dictionary<string, IReadOnlyList<Diagnostic>>
                {
                    ["work"] = diagnostics,
                };
                view.SetDiagnostics(byNode);
                StringAssert.Contains("OW-VAL-004", view.BadgeFor("work")!,
                    "the diagnostic lands on its node's badge");
                Assert.AreEqual(1, view.DiagnosticsFor("work").Count);
                Assert.IsNull(view.BadgeFor("start"),
                    "a node the set does not name keeps no badge");

                // A rebuild keeps the published verdicts — the badge is
                // re-attached to the fresh element.
                view.Rebuild(doc, null);
                StringAssert.Contains("OW-VAL-004", view.BadgeFor("work")!);

                // An empty publish clears.
                view.SetDiagnostics(
                    new Dictionary<string, IReadOnlyList<Diagnostic>>());
                Assert.IsNull(view.BadgeFor("work"));
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void View_DeleteSelection_ReportsOnlyDocumentElements()
        {
            var doc = Doc(
                inputs: new List<WorkflowInput>
                {
                    new WorkflowInput("seed", "core.String", false),
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "work"),
                });
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(doc, null);
                var node = view.ElementFor("work")!;
                view.AddToSelection(node);
                // The start→work document edge is selectable and carries
                // a LegacyEdgeRef — a selected edge is reported.
                Edge? documentEdge = null;
                foreach (var element in view.graphElements)
                {
                    if (element is Edge candidate &&
                        candidate.userData is LegacyEdgeRef)
                    {
                        documentEdge = candidate;
                    }
                    // A boundary element in the selection is not part of
                    // the reported set — it has no document identity.
                    if (element is Node boundary &&
                        boundary.title.StartsWith(
                            "input:", StringComparison.Ordinal))
                    {
                        view.AddToSelection(boundary);
                    }
                }
                Assert.IsNotNull(documentEdge);
                view.AddToSelection(documentEdge!);
                IReadOnlyList<GraphElement>? requested = null;
                view.DeleteRequested = items => requested = items;
                // Drive the real gesture path: the "Delete" command runs
                // DeleteSelectionOperation → the assigned deleteSelection
                // delegate. GraphView.DeleteSelection() bypasses the
                // delegate (it only reaches the elementsToRemove funnel).
                view.deleteSelection("Delete", GraphView.AskUser.DontAskUser);
                Assert.IsNotNull(requested);
                Assert.AreEqual(2, requested!.Count);
                Assert.IsTrue(requested.Contains(node),
                    "the selected node is reported");
                Assert.IsTrue(requested.Contains(documentEdge!),
                    "the selected document edge is reported");
                foreach (var element in requested)
                {
                    Assert.IsTrue(
                        element is LegacyGraphView.LegacyGraphNode ||
                        element is Edge { userData: LegacyEdgeRef },
                        "only document elements are reported: " + element);
                }
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void View_EdgesToCreate_ReportsConnect_AddsNoElement()
        {
            // The endpoint re-drag (EdgeManipulator) and multi-drag reach
            // the port's still-registered default connector — its OnDrop
            // reports the edge through graphViewChanged.edgesToCreate,
            // never our OnDrop. The funnel must turn each reported edge
            // into a ConnectRequested document edit and hand back an
            // empty list, so DefaultEdgeConnectorListener materializes
            // no untagged element.
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(Doc(), null);
                var output = view.ElementFor("start")!.ControlPortFor("next");
                var input = view.ElementFor("work")!.ControlInput;
                (Port output, Port input)? requested = null;
                view.ConnectRequested = (o, i, _) => requested = (o, i);
                var edge = new Edge { output = output, input = input };

                var returned = view.graphViewChanged(new GraphViewChange
                {
                    edgesToCreate = new List<Edge> { edge },
                });

                Assert.IsNotNull(requested,
                    "the reported pair becomes a ConnectRequested document edit");
                Assert.AreSame(output, requested!.Value.output);
                Assert.AreSame(input, requested!.Value.input);
                Assert.IsNotNull(returned.edgesToCreate,
                    "DefaultEdgeConnectorListener iterates the returned " +
                    "list — it must never be null");
                Assert.AreEqual(0, returned.edgesToCreate!.Count,
                    "GraphView must add no edge element itself");
                Assert.AreEqual(0, view.edges.Count(),
                    "no document-less edge element materialized");

                // The custom EdgeConnector's direct report takes the
                // same funnel.
                requested = null;
                view.OnDrop(view, edge);
                Assert.AreSame(output, requested!.Value.output);
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void View_EdgesToCreate_IncompatiblePair_IsRefused()
        {
            // A pair that fails the §H9 仕様 6 pairing produces neither a
            // document edit nor an element — the gesture is refused.
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(Doc(), null);
                var outputA = view.ElementFor("start")!.ControlPortFor("next");
                var outputB = view.ElementFor("work")!.ControlPortFor("next");
                var calls = 0;
                view.ConnectRequested = (_, _, _) => calls++;
                var edge = new Edge { output = outputA, input = outputB };

                var returned = view.graphViewChanged(new GraphViewChange
                {
                    edgesToCreate = new List<Edge> { edge },
                });

                Assert.AreEqual(0, calls, "an incompatible pair is refused");
                Assert.AreEqual(0, returned.edgesToCreate!.Count);
                Assert.AreEqual(0, view.edges.Count());
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void View_MovedElements_CoalesceIntoOneMultiNodeMoveRequest()
        {
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(Doc(positions: new Dictionary<string, LayoutNodePosition>
                {
                    ["start"] = new LayoutNodePosition(0, 0),
                    ["work"] = new LayoutNodePosition(200, 0),
                }), null);
                var start = view.ElementFor("start")!;
                var work = view.ElementFor("work")!;
                Assert.IsTrue(work.capabilities.HasFlag(Capabilities.Movable),
                    "the document node element is movable");
                IReadOnlyDictionary<string, LayoutNodePosition>? requested = null;
                var calls = 0;
                view.MoveRequested = positions =>
                {
                    requested = positions;
                    calls++;
                };

                start.SetPosition(new Rect(10, 20, 0, 0));
                work.SetPosition(new Rect(220, 100, 0, 0));
                view.graphViewChanged(new GraphViewChange
                {
                    movedElements = new List<GraphElement> { start, work },
                });
                work.SetPosition(new Rect(230, 140, 0, 0));
                view.graphViewChanged(new GraphViewChange
                {
                    movedElements = new List<GraphElement> { work },
                });
                Assert.AreEqual(0, calls,
                    "drag notifications are coalesced before the document edit");
                view.FlushPendingMoves();

                Assert.AreEqual(1, calls,
                    "one gesture produces exactly one move request");
                Assert.IsNotNull(requested);
                Assert.AreEqual(2, requested!.Count);
                Assert.AreEqual(10, requested["start"].X);
                Assert.AreEqual(20, requested["start"].Y);
                Assert.AreEqual(230, requested["work"].X,
                    "the later drag step supersedes the earlier rectangle");
                Assert.AreEqual(140, requested["work"].Y);
                view.FlushPendingMoves();
                Assert.AreEqual(1, calls,
                    "the coalesced request is published exactly once");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        // ── §H9 仕様 3: Descriptor ports and registry-facing state ───

        [Test]
        public void View_DescriptorPorts_StandardAndCustom()
        {
            // §H9 仕様 3 / acceptance: nodes of a standard Operation and
            // of a custom Operation alike show the Descriptor's ports.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                WithOut(
                    Op0("test.work", "Standard work.", In("in", "core.Int")),
                    Out("result", "core.Int")),
                Op0("custom.thing", "Custom thing.", In("need", "core.String")));
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
                new NodeData { Id = "thing", Operation = "custom.thing", Version = 1 },
            });
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(doc, snapshot);
                Assert.IsNotNull(
                    FindPort(view, "work", Direction.Input,
                        LegacyGraphView.PortKind.Data, "in"),
                    "the standard Operation's declared input renders");
                Assert.IsNotNull(
                    FindPort(view, "work", Direction.Output,
                        LegacyGraphView.PortKind.Data, "result"),
                    "the standard Operation's declared output renders");
                Assert.IsNotNull(
                    FindPort(view, "thing", Direction.Input,
                        LegacyGraphView.PortKind.Data, "need"),
                    "the custom Operation's declared input renders");
                Assert.IsNotNull(
                    FindPort(view, "work", Direction.Output,
                        LegacyGraphView.PortKind.Control, "next"),
                    "the control output renders as 'next'");
                Assert.IsNotNull(
                    FindPort(view, "thing", Direction.Output,
                        LegacyGraphView.PortKind.Control, "next"),
                    "custom Operations get the same control output");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        [Test]
        public void CustomTypeAndCodec_DescriptorPortRenders_AndValidationUsesCodecWithoutNormalizing()
        {
            // External/custom extension contract: the Descriptor names a
            // type supplied with its own Codec. The editor renders the port
            // generically, validation reaches that Codec, and the stored GUI
            // token remains exactly the user's JsonValue rather than a
            // normalized rewrite.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                Op0("custom.pointed", "External-style custom op.",
                    In("point", "acme.Point"))) with
            {
                Types = TypesWithPoint(),
            };
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData
                {
                    Id = "pointed",
                    Operation = "custom.pointed",
                    Version = 1,
                    Parameters = new Dictionary<string, JToken>
                    {
                        ["point"] = JToken.Parse("{\"x\":1,\"y\":\"bad\"}"),
                    },
                    ParametersPresence = MemberPresence.Present,
                },
            });
            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(doc, snapshot);
                Assert.IsNotNull(
                    FindPort(view, "pointed", Direction.Input,
                        LegacyGraphView.PortKind.Data, "point"),
                    "the custom Descriptor's custom-typed input renders generically");
            }
            finally
            {
                view.RemoveFromHierarchy();
            }

            var diagnostics = Compile(doc, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "pointed"), "OW-TYPE-003",
                "the custom Codec's validation diagnostic reaches the node");
            Assert.AreEqual(
                JTokenType.String,
                doc.Nodes[1].Parameters["point"].ToToken()["y"]!.Type,
                "the invalid member stays exactly as authored");
            Assert.AreEqual(
                "{\"x\":1,\"y\":\"bad\"}",
                doc.Nodes[1].Parameters["point"].CanonicalText,
                "validation never normalizes or rewrites the document token");
        }

        [UnityTest]
        public IEnumerator LiveRegistry_EveryStandardAndAt01Operation_AddsWithDescriptorPorts()
        {
            // SPEC §H9 test 3 / acceptance line 1: use the real published
            // Registry of the TestProject — not a hand-built substitute —
            // enumerate the explicit §I catalog plus the AT-01 custom
            // Operation, offer each through the legacy add-candidate
            // funnel, add its node, and prove the rendered port names are
            // exactly the live Descriptor's control/data ports.
            RegistrySnapshot? snapshot = null;
            var deadline = EditorApplication.timeSinceStartup + 30.0;
            while ((snapshot = LegacyJsonSync.RegistrySnapshot) is null &&
                   EditorApplication.timeSinceStartup < deadline)
            {
                yield return null;
            }
            Assert.IsNotNull(snapshot,
                "the production startup publication must expose the live Registry");
            var live = snapshot!;

            var registeredStandard = live.Operations
                .Where(o => o.Origin == OperationOrigin.Standard &&
                            o.AssemblyName == "OpWeave.Operations")
                .Select(o => o.Descriptor.Id)
                .ToList();
            CollectionAssert.AreEquivalent(
                StandardOperationIds, registeredStandard,
                "the live Registry's standard set must equal the SPEC §I catalog");

            var population = new List<string>(StandardOperationIds)
            {
                "proj.transform.reset",
            };
            var document = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "seed", Operation = "test.work", Version = 1 },
                },
                controlEdges: new List<ControlEdge>());
            var nodeIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var id in population)
            {
                var registered = live.Find(id, 1);
                Assert.IsNotNull(registered,
                    id + "@1 must be registered in the live Registry");

                var page = LegacyOperationSearch.AddCandidates(
                    new OperationSearchRequest
                    {
                        Query = id,
                        Limit = OperationSearchService.MaxLimit,
                        Lang = "en",
                    },
                    document);
                Assert.IsTrue(page.Ok,
                    id + " search failed: " + string.Join(";", page.Diagnostics));
                var offered = false;
                foreach (var item in page.Value!.Items)
                {
                    if (string.Equals(
                        item.Operation.Descriptor.Id, id, StringComparison.Ordinal))
                    {
                        offered = true;
                        Assert.AreSame(registered, item.Operation,
                            "the candidate is the live Registry entry itself");
                        break;
                    }
                }
                Assert.IsTrue(offered,
                    id + " must be offered by the legacy add candidates");

                var nodeId = "n" + nodeIds.Count;
                var added = LegacyDocumentEdits.AddNode(
                    document,
                    registered!.Descriptor.Id,
                    registered.Descriptor.Version,
                    nodeId,
                    40 + 20 * nodeIds.Count,
                    80);
                Assert.IsTrue(added.Applied,
                    id + " add failed: " + string.Join(";", added.Diagnostics));
                document = added.Document!;
                nodeIds[id] = nodeId;
            }
            Assert.AreEqual(38, nodeIds.Count,
                "37 standard Operations plus AT-01 were added");

            var view = new LegacyGraphView();
            try
            {
                view.Rebuild(document, live);
                foreach (var id in population)
                {
                    var descriptor = live.Find(id, 1)!.Descriptor;
                    AssertDescriptorPorts(
                        view, nodeIds[id], descriptor);
                }
            }
            finally
            {
                view.RemoveFromHierarchy();
            }
        }

        private static void AssertDescriptorPorts(
            LegacyGraphView view, string nodeId, OperationDescriptor descriptor)
        {
            var element = view.ElementFor(nodeId);
            Assert.IsNotNull(element, descriptor.Id + " node rendered");
            Assert.IsNotNull(
                FindPort(view, nodeId, Direction.Input,
                    LegacyGraphView.PortKind.Control,
                    LegacyGraphView.ControlInputPortName),
                descriptor.Id + " control input renders");

            CollectionAssert.AreEqual(
                descriptor.ControlOutputs.ToArray(),
                PortNames(element!, Direction.Output, LegacyGraphView.PortKind.Control),
                descriptor.Id + " control output ports must match the Descriptor");
            CollectionAssert.AreEqual(
                descriptor.Inputs.Select(p => p.Name).ToArray(),
                PortNames(element!, Direction.Input, LegacyGraphView.PortKind.Data),
                descriptor.Id + " data input ports must match the Descriptor");
            CollectionAssert.AreEqual(
                descriptor.Outputs.Select(p => p.Name).ToArray(),
                PortNames(element!, Direction.Output, LegacyGraphView.PortKind.Data),
                descriptor.Id + " data output ports must match the Descriptor");
        }

        private static List<string> PortNames(
            LegacyGraphView.LegacyGraphNode element, Direction direction,
            LegacyGraphView.PortKind kind)
        {
            var names = new List<string>();
            foreach (var port in PortsOf(element, direction))
            {
                if (port.userData is LegacyGraphView.PortTag tag && tag.Kind == kind)
                {
                    names.Add(port.portName);
                }
            }
            return names;
        }

        [Test]
        public void ValidateNow_UnknownOperation_ShowsOwOp001()
        {
            // §H9 仕様 3: a node whose Operation the snapshot does not
            // describe is kept — parameters, edges and layout — and
            // reported as OW-OP-001 on the node.
            var snapshot = SnapshotOf(Op0("core.start", "Start."));
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData
                    {
                        Id = "mystery",
                        Operation = "vendor.unknown",
                        Version = 9,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["kept"] = new JValue(7),
                        },
                    },
                },
                controlEdges: new List<ControlEdge>
                {
                    new ControlEdge("start", "mystery"),
                });
            var diagnostics = Compile(doc, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "mystery"), "OW-OP-001",
                "the unknown-Operation node shows OW-OP-001");
            Assert.AreEqual(1, doc.Nodes[1].Parameters.Count,
                "the unknown node's parameters are preserved");
            Assert.AreEqual(1, doc.ControlEdges.Count,
                "the unknown node's edges are preserved");
        }

        // ── §H9 仕様 5: parameter widget paths ───────────────────────

        [Test]
        public void Widget_IntFloat_StoresJsonNumberTokens()
        {
            // The Int/Float widget path stores the parsed JsonValue's own
            // token — no CLR round-trip (C-5): "0.10" stays a binary64
            // token (kept for the type check, not rejected as a long) and
            // an exponent-form integer is kept too.
            Assert.IsTrue(LegacyDocumentEdits.TryParseValueText(
                "work", "n", "0.10", out var pointTen, out _));
            var doc = Doc();
            var applied = LegacyDocumentEdits.SetParameter(
                doc, "work", "n", pointTen!);
            Assert.IsTrue(applied.Applied);
            var stored = applied.Document!.Nodes[1].Parameters["n"];
            Assert.AreEqual(JTokenType.Float, stored.ToToken().Type,
                "\"0.10\" stays a floating token — the Int64 gate is gone");
            Assert.AreEqual(0.1, stored.ToToken().Value<double>());

            Assert.IsTrue(LegacyDocumentEdits.TryParseValueText(
                "work", "n", "1e20", out var big, out _));
            var bigger = LegacyDocumentEdits.SetParameter(
                doc, "work", "n", big!);
            Assert.IsTrue(bigger.Applied,
                "an exponent-form number beyond Int64 is kept, not " +
                "wrongly rejected");
            Assert.AreEqual(
                JTokenType.Float,
                bigger.Document!.Nodes[1].Parameters["n"].ToToken().Type);

            // A pure-integer literal beyond Int64 is not a representable
            // JSON value (§0.3): refused as OW-WF-001, document untouched.
            Assert.IsFalse(LegacyDocumentEdits.TryParseValueText(
                "work", "n", "99999999999999999999", out _, out var error));
            Assert.AreEqual("OW-WF-001", error!.Code);
        }

        [Test]
        public void Widget_Bool_WritesBooleanToken()
        {
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "flag", new JValue(true));
            Assert.IsTrue(result.Applied);
            var stored = result.Document!.Nodes[1].Parameters["flag"];
            Assert.AreEqual(JTokenType.Boolean, stored.ToToken().Type);
            Assert.IsTrue(stored.ToToken().Value<bool>());
        }

        [Test]
        public void Widget_Text_WritesStringToken()
        {
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "name", new JValue("typed text"));
            Assert.IsTrue(result.Applied);
            var stored = result.Document!.Nodes[1].Parameters["name"];
            Assert.AreEqual(JTokenType.String, stored.ToToken().Type);
            Assert.AreEqual("typed text", stored.ToToken().Value<string>());
        }

        [Test]
        public void Widget_Json_KeepsTokenAsEntered()
        {
            // The generic JSON editor writes a core.Json parameter as
            // entered. "5" must land as the Int64 token 5 — a double
            // round-trip would store 5e0 and fail this assertion.
            Assert.IsTrue(LegacyDocumentEdits.TryParseValueText(
                "work", "cfg", "5", out var token, out _));
            var doc = Doc();
            var result = LegacyDocumentEdits.SetParameter(
                doc, "work", "cfg", token!);
            Assert.IsTrue(result.Applied);
            var stored = result.Document!.Nodes[1].Parameters["cfg"];
            Assert.AreEqual(JTokenType.Integer, stored.ToToken().Type);
            Assert.AreEqual("5", stored.CanonicalText,
                "the Int64 token survives — a float round-trip writes 5e0");

            Assert.IsTrue(LegacyDocumentEdits.TryParseValueText(
                "work", "cfg", "{\"b\": [true, null], \"a\": 0.5}",
                out var composite, out _));
            var again = LegacyDocumentEdits.SetParameter(
                result.Document!, "work", "cfg", composite!);
            Assert.IsTrue(again.Applied);
            Assert.IsTrue(JToken.DeepEquals(
                JToken.Parse("{\"b\": [true, null], \"a\": 0.5}"),
                again.Document!.Nodes[1].Parameters["cfg"].ToToken()),
                "the entered composite token is kept");
        }

        [Test]
        public void Widget_TypeInvalidKeptValue_ShowsOwType003()
        {
            // §H9 仕様 5: a parseable value whose type does not fit is
            // kept — the D3 type check shows OW-TYPE-003 on the node.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                Op0("test.work", "Work.", In("in", "core.Int")));
            Assert.IsTrue(LegacyDocumentEdits.TryParseValueText(
                "work", "in", "0.10", out var token, out _));
            var doc = Doc();
            var applied = LegacyDocumentEdits.SetParameter(
                doc, "work", "in", token!);
            Assert.IsTrue(applied.Applied,
                "the type-invalid-but-representable value is kept");
            var diagnostics = Compile(applied.Document!, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "work"), "OW-TYPE-003",
                "the kept mistyped value shows OW-TYPE-003 on the node");
            Assert.AreEqual(
                JTokenType.Float,
                applied.Document!.Nodes[1].Parameters["in"].ToToken().Type,
                "the entered value itself is preserved");
        }

        [Test]
        public void Apply_NoOpEdit_ReturnsNotApplied()
        {
            // An edit producing an identical document reports
            // not-applied — the session's own rule — so no rebuild or
            // dirty flag fires (C-5).
            var doc = Doc();
            var cleared = LegacyDocumentEdits.ClearParameter(
                doc, "work", "neverSet");
            Assert.IsFalse(cleared.Applied,
                "clearing an absent parameter changes nothing");
            Assert.IsNull(cleared.Document);
            Assert.IsEmpty(cleared.Diagnostics);

            var set = LegacyDocumentEdits.SetParameter(
                doc, "work", "n", new JValue(5));
            Assert.IsTrue(set.Applied);
            var again = LegacyDocumentEdits.SetParameter(
                set.Document!, "work", "n", new JValue(5));
            Assert.IsFalse(again.Applied,
                "writing the same value is a no-op, not a rebuild");
        }

        // ── §H9 仕様 6: invalid-but-kept connections ─────────────────

        [Test]
        public void Connect_BranchMergeCycle_KeptAndShownOnAffectedNodes()
        {
            // §H9 仕様 6/テスト: branch, merge and cycle connections are
            // created and kept; validation shows OW-VAL-004 on the
            // branching and merging nodes and OW-VAL-003 on the node
            // closing the cycle.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."), Op0("test.work", "Work."));
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "a", Operation = "test.work", Version = 1 },
                new NodeData { Id = "b", Operation = "test.work", Version = 1 },
                new NodeData { Id = "c", Operation = "test.work", Version = 1 },
                new NodeData { Id = "d", Operation = "test.work", Version = 1 },
            });
            var r1 = LegacyDocumentEdits.ConnectControl(doc, "start", "next", "a");
            var r2 = LegacyDocumentEdits.ConnectControl(
                r1.Document!, "a", "next", "b");
            var r3 = LegacyDocumentEdits.ConnectControl(
                r2.Document!, "a", "next", "c");
            var r4 = LegacyDocumentEdits.ConnectControl(
                r3.Document!, "d", "next", "b");
            var r5 = LegacyDocumentEdits.ConnectControl(
                r4.Document!, "c", "next", "a");
            foreach (var result in new[] { r2, r3, r4, r5 })
            {
                Assert.IsTrue(result.Applied,
                    "a representable v1-invalid edge is created and kept");
            }
            var after = r5.Document!;
            Assert.AreEqual(5, after.ControlEdges.Count,
                "every edge stays — no implicit replace or delete");
            var diagnostics = Compile(after, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "a"), "OW-VAL-004",
                "the branching node shows OW-VAL-004");
            CollectionAssert.Contains(
                CodesFor(diagnostics, "b"), "OW-VAL-004",
                "the merging node shows OW-VAL-004");
            CollectionAssert.Contains(
                CodesFor(diagnostics, "c"), "OW-VAL-003",
                "the node closing the cycle shows OW-VAL-003");
        }

        [Test]
        public void ConnectData_TypeMismatch_KeptAndShowsOwType002()
        {
            // §H9 仕様 6/テスト: a type-mismatched data edge is created
            // and kept; the fed node shows OW-TYPE-002.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                WithOut(Op0("test.src", "Source."), Out("result", "core.Int")),
                Op0("test.work", "Work.", In("in", "core.String")));
            var doc = Doc(nodes: new List<NodeData>
            {
                new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                new NodeData { Id = "src", Operation = "test.src", Version = 1 },
                new NodeData { Id = "work", Operation = "test.work", Version = 1 },
            });
            var connected = LegacyDocumentEdits.ConnectData(
                doc, "src", "result", "work", "in");
            Assert.IsTrue(connected.Applied,
                "the mismatched edge is created and kept");
            var diagnostics = Compile(connected.Document!, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "work"), "OW-TYPE-002",
                "the fed node shows OW-TYPE-002");
            Assert.AreEqual(1, connected.Document!.DataEdges.Count);
        }

        [Test]
        public void ConnectData_SecondEdgeIntoBoundInput_ShowsOwVal006()
        {
            // §H9 仕様 6/テスト: a second edge into a connected input is
            // created and kept; the fed node shows OW-VAL-006.
            var snapshot = SnapshotOf(
                Op0("core.start", "Start."),
                WithOut(Op0("test.src", "Source."), Out("result", "core.Int")),
                Op0("test.work", "Work.", In("in", "core.Int")));
            var doc = Doc(
                nodes: new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "a", Operation = "test.src", Version = 1 },
                    new NodeData { Id = "b", Operation = "test.src", Version = 1 },
                    new NodeData { Id = "work", Operation = "test.work", Version = 1 },
                },
                dataEdges: new List<DataEdge>
                {
                    new DataEdge(
                        new PortRef("a", "result"), new PortRef("work", "in")),
                });
            var second = LegacyDocumentEdits.ConnectData(
                doc, "b", "result", "work", "in");
            Assert.IsTrue(second.Applied,
                "the second supplier is created and kept");
            Assert.AreEqual(2, second.Document!.DataEdges.Count);
            var diagnostics = Compile(second.Document!, snapshot);
            CollectionAssert.Contains(
                CodesFor(diagnostics, "work"), "OW-VAL-006",
                "the doubly-supplied input shows OW-VAL-006");
        }
    }
}
