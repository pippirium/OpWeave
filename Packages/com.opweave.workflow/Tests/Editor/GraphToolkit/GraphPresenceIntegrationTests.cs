#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-20 [Edit] tests (SPEC §A2 member presence, §0.6 SG-17, §H7;
// owner decision OD-08) — local:T-W5.3-20:gtk-presence-regression: the
// Core member-presence contract flows through GraphToolkit. Import
// records the §A2 presence of every member the graph cannot hold on the
// serialized SG-17 carriers (node extrasJson, variable payloads), a
// graph-asset save/reopen keeps them, and export emits absent,
// explicit-null and explicit-empty distinctly — an edit never drops a
// presence state, and a malformed carrier member is diagnosed like every
// other malformed payload rather than silently dropped. Below 6000.5
// the OpWeave.GraphToolkit asmdef is excluded and this file compiles to
// nothing.
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using Unity.GraphToolkit.Editor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    internal sealed class GraphPresenceIntegrationTests
    {
        // The same state matrix as the DocumentServices fixture, shaped
        // for the graph: explicit null (title, tags, dataEdges, the input
        // description, node "alpha"'s parameters/label, a policy scalar),
        // explicit empty (outputs, node "beta"'s parameters), present
        // values (inputs, inputBindings, a label/policy value) and absent
        // (description — never materialized). "layout" is GUI-owned: the
        // export regenerates it from node positions, so an absent member
        // is produced as the real positions (never the other way around).
        private const string FixturePresence = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.presence.gtk"",
  ""title"": null,
  ""tags"": null,
  ""inputs"": [
    { ""id"": ""scene"", ""type"": ""unity.SceneRef"", ""required"": true, ""description"": null }
  ],
  ""outputs"": [],
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""alpha"", ""operation"": ""test.conv.alpha"", ""version"": 1,
      ""parameters"": null, ""label"": null },
    { ""id"": ""beta"", ""operation"": ""test.conv.beta"", ""version"": 1,
      ""parameters"": {}, ""label"": ""bee"",
      ""policy"": { ""timeoutSeconds"": null, ""maxAttempts"": 4 } }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""alpha"" },
    { ""from"": ""alpha"", ""to"": ""beta"" }
  ],
  ""dataEdges"": null,
  ""inputBindings"": [
    { ""fromInput"": ""scene"", ""to"": { ""node"": ""alpha"", ""port"": ""target"" } }
  ],
  ""x-ext"": ""presence""
}";

        private Func<RegistrySnapshot?>? _previousSource;
        private string _jsonDir = null!;

        [SetUp]
        public void SetUp()
        {
            _previousSource = GraphToolkitRegistry.SnapshotSource;
            var snapshot = GraphJsonConversionTests.BuildSnapshot();
            GraphToolkitRegistry.SnapshotSource = () => snapshot;
            _jsonDir = Path.Combine(
                Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
                "Temp", "OpWeaveGraphPresenceTests");
            Directory.CreateDirectory(_jsonDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (_previousSource is not null)
            {
                GraphToolkitRegistry.SnapshotSource = _previousSource;
                _previousSource = null;
            }
            if (Directory.Exists(_jsonDir))
            {
                Directory.Delete(_jsonDir, true);
            }
        }

        private string JsonPath(string name) => Path.Combine(_jsonDir, name);

        private static void AssertMemberState(JObject owner, string name, JTokenType type) =>
            Assert.AreEqual(type, owner[name]!.Type,
                $"member \"{name}\" must keep its §A2 presence state");

        // The member-level view of the fixture's presence matrix on an
        // exported document's §A3 write.
        private static void AssertPresenceMembers(JObject written)
        {
            AssertMemberState(written, "title", JTokenType.Null);
            AssertMemberState(written, "tags", JTokenType.Null);
            Assert.IsFalse(written.ContainsKey("description"),
                "an absent member is never materialized");
            AssertMemberState(written, "outputs", JTokenType.Array);
            Assert.AreEqual(0, ((JArray)written["outputs"]!).Count,
                "an explicit \"outputs\": [] stays an empty array");
            AssertMemberState(written, "dataEdges", JTokenType.Null);

            var inputs = (JArray)written["inputs"]!;
            var scene = inputs.OfType<JObject>()
                .Single(i => (string?)i["id"] == "scene");
            AssertMemberState(scene, "description", JTokenType.Null);

            var nodes = (JArray)written["nodes"]!;
            var alpha = nodes.OfType<JObject>()
                .Single(n => (string?)n["id"] == "alpha");
            AssertMemberState(alpha, "parameters", JTokenType.Null);
            AssertMemberState(alpha, "label", JTokenType.Null);

            var beta = nodes.OfType<JObject>()
                .Single(n => (string?)n["id"] == "beta");
            AssertMemberState(beta, "parameters", JTokenType.Object);
            Assert.AreEqual(0, beta["parameters"]!.Count(),
                "an explicit \"parameters\": {} stays an empty object");
            AssertMemberState(beta, "label", JTokenType.String);
            var policy = (JObject)beta["policy"]!;
            AssertMemberState(policy, "timeoutSeconds", JTokenType.Null);
            Assert.AreEqual(4, (int)policy["maxAttempts"]!);

            var start = nodes.OfType<JObject>()
                .Single(n => (string?)n["id"] == "start");
            Assert.IsFalse(start.ContainsKey("parameters"));
            Assert.IsFalse(start.ContainsKey("label"));

            Assert.IsTrue(written.ContainsKey("x-ext"),
                "unknown x-* content survives the export");
            Assert.AreEqual("presence", (string?)written["x-ext"]);
        }

        // The marker-level view on the exported document model.
        private static void AssertPresenceMarkers(WorkflowDocument document)
        {
            Assert.AreEqual(MemberPresence.Null, document.TitlePresence);
            Assert.AreEqual(MemberPresence.Null, document.TagsPresence);
            Assert.AreEqual(MemberPresence.Absent, document.DescriptionPresence);
            Assert.AreEqual(MemberPresence.Present, document.OutputsPresence);
            Assert.AreEqual(MemberPresence.Null, document.DataEdgesPresence);
            Assert.AreEqual(MemberPresence.Present, document.InputBindingsPresence);
            Assert.AreEqual(
                MemberPresence.Null, document.Inputs[0].DescriptionPresence);

            var alpha = document.Nodes.Single(n => n.Id == "alpha");
            Assert.AreEqual(MemberPresence.Null, alpha.ParametersPresence);
            Assert.AreEqual(MemberPresence.Null, alpha.LabelPresence);

            var beta = document.Nodes.Single(n => n.Id == "beta");
            Assert.AreEqual(MemberPresence.Present, beta.ParametersPresence);
            Assert.AreEqual(MemberPresence.Present, beta.LabelPresence);
            var policy = beta.Policy!;
            Assert.AreEqual(MemberPresence.Null, policy.TimeoutSecondsPresence);
            Assert.AreEqual(4, policy.MaxAttempts);
            Assert.AreEqual(MemberPresence.Absent, policy.MaxAttemptsPresence);
        }

        // Simulates an asset reopen (the same element-instance rebuild a
        // domain reload performs): the graph is serialized to its asset
        // and re-instantiated, so only serialized carrier state survives.
        private static OpWeaveGraph ReloadGraph(OpWeaveGraph graph)
        {
            GraphDatabase.SaveGraph(graph);
            var reloaded = GraphDatabase.LoadGraph<OpWeaveGraph>(
                GraphDatabase.GetGraphAssetPath(graph));
            Assert.IsNotNull(reloaded, "the graph asset must reload from disk");
            return reloaded!;
        }

        // ── import → export round-trips ────────────────────────────────

        [Test]
        public void Export_PresenceFixture_MemberStatesSurvive()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var read = GraphJsonConverter.Import(graph, FixturePresence);
                Assert.IsTrue(read.Ok, "the fixture must read");
                var baseline = read.Value!;

                var exported = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exported.Ok, "the export must produce a document");

                AssertPresenceMarkers(exported.Value!);
                AssertPresenceMembers(
                    JObject.Parse(WorkflowSerializer.Write(exported.Value!)));
            });
        }

        [Test]
        public void Save_PresenceFile_WrittenStatesPreserved()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var path = JsonPath("presence.opweave.json");
                var baseline = GraphJsonConverter.Import(graph, FixturePresence).Value!;
                File.WriteAllText(path, FixturePresence);

                var result = GraphJsonFile.SaveToFile(
                    graph, path, baseline, explicitOverwrite: false);
                Assert.AreEqual(DocumentSaveStatus.Saved, result.Status,
                    "error: " + result.ErrorMessage);

                AssertPresenceMembers(JObject.Parse(File.ReadAllText(path)));
            });
        }

        // ── the serialized carriers hold the markers across a reopen ────

        [Test]
        public void Reload_PresenceStates_SurviveGraphAssetSerialization()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var baseline = GraphJsonConverter.Import(graph, FixturePresence).Value!;
                var reloaded = ReloadGraph(graph);

                var exported = GraphJsonConverter.Export(reloaded, baseline);
                Assert.IsTrue(exported.Ok,
                    "the reloaded graph must still export");
                Assert.AreEqual(
                    baseline.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "the reopen yields the same semantic document");
                AssertPresenceMarkers(exported.Value!);
                AssertPresenceMembers(
                    JObject.Parse(WorkflowSerializer.Write(exported.Value!)));
            });
        }

        // ── an edit never drops or invents a presence state ─────────────

        [Test]
        public void Export_AfterNodeRename_PresenceStatesSurvive()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var baseline = GraphJsonConverter.Import(graph, FixturePresence).Value!;
                var alpha = graph.GetNodes()
                    .OfType<OperationNode>()
                    .Single(n => n.nodeId == "alpha");
                alpha.nodeId = "renamed";

                var exported = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exported.Ok);
                var written = JObject.Parse(
                    WorkflowSerializer.Write(exported.Value!));

                var renamed = ((JArray)written["nodes"]!).OfType<JObject>()
                    .Single(n => (string?)n["id"] == "renamed");
                AssertMemberState(renamed, "parameters", JTokenType.Null);
                AssertMemberState(renamed, "label", JTokenType.Null);
                AssertMemberState(written, "dataEdges", JTokenType.Null);
                AssertMemberState(written, "outputs", JTokenType.Array);
            });
        }

        // ── carried outputs[] keep description presence (T-W5.3-20-1) ─────
        //
        // A carried outputs[] entry — its "from" port the graph cannot
        // connect — is recorded through EncodeOutput, which must mirror
        // EncodeOutputPayload's explicit-null branch or the wire loses
        // "description": null (§A2, OD-08). "ghost" runs an Operation the
        // test Registry does not register, so no output port exists and
        // every wire naming it is carried verbatim; "beta" takes the live
        // path through the variable payload.
        private const string FixtureCarriedOutputs = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.presence.carriedout"",
  ""outputs"": [
    { ""id"": ""live"", ""from"": { ""node"": ""beta"", ""port"": ""info"" }, ""description"": null },
    { ""id"": ""carried"", ""from"": { ""node"": ""ghost"", ""port"": ""info"" }, ""description"": null },
    { ""id"": ""described"", ""from"": { ""node"": ""ghost"", ""port"": ""done"" }, ""description"": ""kept"" },
    { ""id"": ""bare"", ""from"": { ""node"": ""ghost"", ""port"": ""other"" } }
  ],
  ""nodes"": [
    { ""id"": ""ghost"", ""operation"": ""test.conv.missing"", ""version"": 1 },
    { ""id"": ""beta"", ""operation"": ""test.conv.beta"", ""version"": 1 }
  ],
  ""controlEdges"": []
}";

        [Test]
        public void Export_CarriedOutputs_DescriptionPresenceSurvives()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var read = GraphJsonConverter.Import(graph, FixtureCarriedOutputs);
                Assert.IsTrue(read.Ok, "the fixture must read");
                var baseline = read.Value!;

                var exported = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exported.Ok, "the export must produce a document");
                Assert.AreEqual(
                    baseline.Canonical.CanonicalText,
                    exported.Value!.Canonical.CanonicalText,
                    "a carried outputs[] entry must round-trip its " +
                    "description's §A2 presence verbatim");
                var doc = exported.Value!;
                Assert.AreEqual(MemberPresence.Null,
                    doc.Outputs.Single(o => o.Id == "live").DescriptionPresence,
                    "the live path keeps explicit null through the variable payload");
                Assert.AreEqual(MemberPresence.Null,
                    doc.Outputs.Single(o => o.Id == "carried").DescriptionPresence,
                    "the carried wire keeps explicit null verbatim");
                Assert.AreEqual("kept",
                    doc.Outputs.Single(o => o.Id == "described").Description,
                    "a carried description value is preserved");
                Assert.AreEqual(MemberPresence.Absent,
                    doc.Outputs.Single(o => o.Id == "bare").DescriptionPresence,
                    "absent stays absent on the carried path");

                var outputs = (JArray)JObject
                    .Parse(WorkflowSerializer.Write(doc))["outputs"]!;
                var carried = outputs.OfType<JObject>()
                    .Single(o => (string?)o["id"] == "carried");
                AssertMemberState(carried, "description", JTokenType.Null);
                var live = outputs.OfType<JObject>()
                    .Single(o => (string?)o["id"] == "live");
                AssertMemberState(live, "description", JTokenType.Null);
                var bare = outputs.OfType<JObject>()
                    .Single(o => (string?)o["id"] == "bare");
                Assert.IsFalse(bare.ContainsKey("description"),
                    "an absent member is never materialized");
            });
        }

        // ── malformed content fails closed ──────────────────────────────

        [Test]
        public void Export_MalformedParametersMarker_DiagnosedAndSaveRefused()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                var baseline = GraphJsonConverter.Import(graph, FixturePresence).Value!;
                var alpha = graph.GetNodes()
                    .OfType<OperationNode>()
                    .Single(n => n.nodeId == "alpha");
                // A hand-edited extras carrier whose "parameters" member is
                // no presence marker: the export diagnoses it like every
                // other malformed carrier payload (SPEC §0.6 SG-17).
                alpha.extrasJson =
                    @"{""importedAs"":""alpha"",""parameters"":""bogus""}";

                var exported = GraphJsonConverter.Export(graph, baseline);
                Assert.IsTrue(exported.Ok);
                Assert.IsTrue(
                    exported.Diagnostics.Any(d => d.Code == ErrorCodes.OW_UNITY_002),
                    "a malformed presence marker is diagnosed, never silently dropped");

                var path = JsonPath("malmarker.opweave.json");
                File.WriteAllText(path, FixturePresence);
                var result = GraphJsonFile.SaveToFile(
                    graph, path, baseline, explicitOverwrite: false);
                Assert.AreEqual(DocumentSaveStatus.InvalidDocument, result.Status,
                    "the save refuses to silently drop the malformed carrier");
                Assert.AreEqual(FixturePresence, File.ReadAllText(path),
                    "the file is left untouched");
            });
        }

        [Test]
        public void Import_MalformedDocumentMember_Refused()
        {
            GraphJsonConversionTests.WithGraph(graph =>
            {
                // "inputs" must be an array or null; a number fails the
                // §A3 read (OW-WF-001) — the import fails closed.
                const string malformed = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.presence.bad"",
  ""inputs"": 5,
  ""nodes"": [ { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 } ],
  ""controlEdges"": []
}";
                var read = GraphJsonConverter.Import(graph, malformed);
                Assert.IsFalse(read.Ok);
                Assert.IsTrue(
                    read.Diagnostics.Any(d => d.Code == ErrorCodes.OW_WF_001));
            });
        }
    }
}
#endif
