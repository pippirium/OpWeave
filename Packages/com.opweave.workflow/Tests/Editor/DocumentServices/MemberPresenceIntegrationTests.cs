#nullable enable

// T-W5.3-20 [Edit] tests (SPEC §A2 member presence, §A3, §0.6 SG-17,
// §H7 item 3; owner decision OD-08) —
// local:T-W5.3-20:document-member-presence-integration: the Core
// member-presence contract flows through DocumentServices. The session's
// explicit WorkflowDocumentData projection keeps every §A2 presence
// marker — a ToData → ApplyReplacement of the same projection is a
// no-op, never a state-collapsing rewrite — the write/carry/save path
// emits absent, explicit-null and explicit-empty distinctly, unknown
// x-* and non-GUI content still carry byte-exact, and malformed content
// fails closed. This assembly references no GTK type and compiles on
// every supported Editor.
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class MemberPresenceIntegrationTests
    {
        // One document that exercises every §A2 presence state the ticket
        // integrates: explicit null (title, outputs, inputBindings, the
        // null parameters/label of node "a", the input description and a
        // policy scalar), explicit empty (tags, dataEdges, the
        // empty-positions layout, node "b"'s parameters), present values
        // (inputs, controlEdges, a label/policy value) and absent
        // (description — never materialized).
        private const string FixturePresence = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.presence.ds"",
  ""title"": null,
  ""tags"": [],
  ""inputs"": [
    { ""id"": ""one"", ""type"": ""core.String"", ""required"": false, ""description"": null },
    { ""id"": ""two"", ""type"": ""core.String"", ""required"": true }
  ],
  ""outputs"": null,
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""a"", ""operation"": ""test.op"", ""version"": 2,
      ""parameters"": null, ""label"": null },
    { ""id"": ""b"", ""operation"": ""test.op"", ""version"": 2,
      ""parameters"": {}, ""label"": ""bee"",
      ""policy"": { ""timeoutSeconds"": null, ""maxAttempts"": 3 } }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""a"" } ],
  ""dataEdges"": [],
  ""inputBindings"": null,
  ""layout"": { ""nodes"": {}, ""notes"": [] },
  ""x-ext"": { ""keep"": [1, 2] }
}";

        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveMemberPresenceTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            WorkflowDocumentFile.ReplaceRetryClock = DefaultClock;
            WorkflowDocumentFile.ReplaceRetrySleep = _ => { };
            WorkflowDocumentFile.FlushToDiskForTesting = null;
            WorkflowDocumentFile.DirectorySyncProbe = null;
        }

        [TearDown]
        public void TearDown()
        {
            WorkflowDocumentFile.ReplaceRetryClock = DefaultClock;
            WorkflowDocumentFile.ReplaceRetrySleep = _ => { };
            WorkflowDocumentFile.FlushToDiskForTesting = null;
            WorkflowDocumentFile.DirectorySyncProbe = null;
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        private static long DefaultClock() =>
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private string PathTo(string name) => Path.Combine(_dir, name);

        private static WorkflowDocument ReadDocument(string text)
        {
            var read = WorkflowSerializer.Read(text);
            Assert.IsTrue(read.Ok, "the fixture must parse");
            return read.Value!;
        }

        private static JObject Node(JObject written, string id) =>
            ((JArray)written["nodes"]!)
                .OfType<JObject>()
                .Single(n => (string?)n["id"] == id);

        private static void AssertMemberState(JObject owner, string name, JTokenType type) =>
            Assert.AreEqual(type, owner[name]!.Type,
                $"member \"{name}\" must keep its §A2 presence state");

        private static void AssertPresenceMembers(JObject written)
        {
            AssertMemberState(written, "title", JTokenType.Null);
            Assert.IsFalse(written.ContainsKey("description"),
                "an absent member is never materialized");
            AssertMemberState(written, "tags", JTokenType.Array);
            Assert.AreEqual(0, ((JArray)written["tags"]!).Count,
                "an explicit \"tags\": [] stays an empty array");
            AssertMemberState(written, "outputs", JTokenType.Null);
            AssertMemberState(written, "dataEdges", JTokenType.Array);
            Assert.AreEqual(0, ((JArray)written["dataEdges"]!).Count);
            AssertMemberState(written, "inputBindings", JTokenType.Null);
            AssertMemberState(written, "layout", JTokenType.Object);

            var inputs = (JArray)written["inputs"]!;
            var inputOne = inputs.OfType<JObject>()
                .Single(i => (string?)i["id"] == "one");
            AssertMemberState(inputOne, "description", JTokenType.Null);
            var inputTwo = inputs.OfType<JObject>()
                .Single(i => (string?)i["id"] == "two");
            Assert.IsFalse(inputTwo.ContainsKey("description"),
                "an absent input description stays absent");

            var nodeA = Node(written, "a");
            AssertMemberState(nodeA, "parameters", JTokenType.Null);
            AssertMemberState(nodeA, "label", JTokenType.Null);

            var nodeB = Node(written, "b");
            AssertMemberState(nodeB, "parameters", JTokenType.Object);
            Assert.AreEqual(0, nodeB["parameters"]!.Count(),
                "an explicit \"parameters\": {} stays an empty object");
            AssertMemberState(nodeB, "label", JTokenType.String);
            var policy = (JObject)nodeB["policy"]!;
            AssertMemberState(policy, "timeoutSeconds", JTokenType.Null);
            Assert.AreEqual(3, (int)policy["maxAttempts"]!);

            var start = Node(written, "start");
            Assert.IsFalse(start.ContainsKey("parameters"));
            Assert.IsFalse(start.ContainsKey("label"));
            Assert.IsFalse(start.ContainsKey("policy"));

            Assert.IsTrue(written.ContainsKey("x-ext"),
                "unknown x-* content survives the write");
            Assert.IsTrue(JToken.DeepEquals(
                JObject.Parse(@"{""keep"": [1, 2]}"), written["x-ext"]!));
        }

        // ── session projection ─────────────────────────────────────────

        [Test]
        public void Load_PresenceFixture_RecordsEveryMarker()
        {
            var document = ReadDocument(FixturePresence);

            Assert.AreEqual(MemberPresence.Null, document.TitlePresence);
            Assert.AreEqual(MemberPresence.Absent, document.DescriptionPresence);
            Assert.AreEqual(MemberPresence.Present, document.TagsPresence);
            Assert.AreEqual(MemberPresence.Present, document.InputsPresence);
            Assert.AreEqual(MemberPresence.Null, document.OutputsPresence);
            Assert.AreEqual(MemberPresence.Present, document.DataEdgesPresence);
            Assert.AreEqual(MemberPresence.Null, document.InputBindingsPresence);
            Assert.AreEqual(MemberPresence.Present, document.LayoutPresence);
            Assert.AreEqual(
                MemberPresence.Null, document.Inputs[0].DescriptionPresence);
            Assert.AreEqual(
                MemberPresence.Absent, document.Inputs[1].DescriptionPresence);

            var nodeA = document.Nodes.Single(n => n.Id == "a");
            Assert.AreEqual(MemberPresence.Null, nodeA.ParametersPresence);
            Assert.AreEqual(MemberPresence.Null, nodeA.LabelPresence);

            var nodeB = document.Nodes.Single(n => n.Id == "b");
            Assert.AreEqual(MemberPresence.Present, nodeB.ParametersPresence);
            Assert.AreEqual(MemberPresence.Present, nodeB.LabelPresence);
            var policy = nodeB.Policy!;
            Assert.AreEqual(MemberPresence.Null, policy.TimeoutSecondsPresence);
            Assert.AreEqual(3, policy.MaxAttempts);
            Assert.AreEqual(MemberPresence.Absent, policy.MaxAttemptsPresence);

            var start = document.Nodes.Single(n => n.Id == "start");
            Assert.AreEqual(MemberPresence.Absent, start.ParametersPresence);
            Assert.AreEqual(MemberPresence.Absent, start.LabelPresence);
        }

        [Test]
        public void SessionProjection_PresenceFixture_IsANoOpReplacement()
        {
            var document = ReadDocument(FixturePresence);
            var session = WorkflowDocumentSession.Link(document);

            // The explicit WorkflowDocumentData projection is the session's
            // controlled-edit surface: rebuilding the same document through
            // it must produce byte-identical output — any dropped presence
            // marker would rewrite the document and collapse the state.
            var result = session.ApplyReplacement(
                WorkflowDocumentSession.ToData(document));

            Assert.IsTrue(result.NoOp,
                "the projection must keep every §A2 presence marker");
            Assert.IsFalse(result.Applied);
            Assert.IsFalse(session.IsDirty);
        }

        [Test]
        public void SessionEdit_PresenceStatesSurviveAdoptedDocument()
        {
            var document = ReadDocument(FixturePresence);
            var session = WorkflowDocumentSession.Link(document);
            var data = WorkflowDocumentSession.ToData(document);
            data.Title = "edited title";

            var result = session.ApplyReplacement(data);
            Assert.IsTrue(result.Applied, "a real edit must be adopted");
            var adopted = result.Document;

            // The edited member moved to Present; every other marker is
            // untouched.
            Assert.AreEqual(MemberPresence.Present, adopted.TitlePresence);
            Assert.AreEqual(MemberPresence.Null, adopted.OutputsPresence);
            Assert.AreEqual(MemberPresence.Null, adopted.InputBindingsPresence);
            Assert.AreEqual(MemberPresence.Present, adopted.TagsPresence);
            var nodeA = adopted.Nodes.Single(n => n.Id == "a");
            Assert.AreEqual(MemberPresence.Null, nodeA.ParametersPresence);
            Assert.AreEqual(MemberPresence.Null, nodeA.LabelPresence);
            var nodeB = adopted.Nodes.Single(n => n.Id == "b");
            var policyB = nodeB.Policy!;
            Assert.AreEqual(MemberPresence.Null, policyB.TimeoutSecondsPresence);
            Assert.AreEqual(3, policyB.MaxAttempts);
            Assert.AreEqual(MemberPresence.Absent, policyB.MaxAttemptsPresence);
        }

        // ── write / carry / save round-trips ───────────────────────────

        [Test]
        public void BuildOutput_PresenceFixture_EmitsEachMemberState()
        {
            var document = ReadDocument(FixturePresence);
            var written = JObject.Parse(
                WorkflowDocumentFile.BuildOutput(document, FixturePresence).Text);
            AssertPresenceMembers(written);
        }

        [Test]
        public void SaveToFile_PresenceFile_KeepsMemberStates()
        {
            var path = PathTo("presence.opweave.json");
            File.WriteAllText(path, FixturePresence);
            var baseline = ReadDocument(FixturePresence);

            var result = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwned => Result<WorkflowDocument>.Success(nonOwned),
                explicitOverwrite: false);
            Assert.AreEqual(DocumentSaveStatus.Saved, result.Status,
                "error: " + result.ErrorMessage);

            AssertPresenceMembers(JObject.Parse(File.ReadAllText(path)));

            // The written file still reads with the same markers.
            var reread = WorkflowDocumentFile.Read(path);
            Assert.IsNotNull(reread.ParsedDocument);
            Assert.AreEqual(
                MemberPresence.Null, reread.ParsedDocument!.OutputsPresence);
            Assert.AreEqual(
                MemberPresence.Present, reread.ParsedDocument.TagsPresence);
        }

        // ── malformed content fails closed ─────────────────────────────

        [Test]
        public void SaveToFile_MalformedMember_RefusesAndLeavesFile()
        {
            var path = PathTo("malformed.opweave.json");
            // "inputs" must be an array or null; a number fails the §A3
            // read (OW-WF-001), so the save fails closed and the file is
            // never touched.
            const string malformed = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.presence.bad"",
  ""inputs"": 5,
  ""nodes"": [],
  ""controlEdges"": []
}";
            File.WriteAllText(path, malformed);
            var baseline = ReadDocument(FixturePresence);

            var result = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwned => Result<WorkflowDocument>.Success(nonOwned),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.InvalidJson, result.Status);
            Assert.AreEqual(malformed, File.ReadAllText(path),
                "unparseable content is never destroyed");
        }

        [Test]
        public void SaveToFile_UnparseableFile_RefusesEvenExplicitOverwrite()
        {
            var path = PathTo("broken.opweave.json");
            File.WriteAllText(path, "{ not a document");
            var baseline = ReadDocument(FixturePresence);

            var result = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwned => Result<WorkflowDocument>.Success(nonOwned),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.InvalidJson, result.Status);
            Assert.AreEqual("{ not a document", File.ReadAllText(path));
        }

        [Test]
        public void BuildOutput_MalformedCarryText_Refused()
        {
            var document = ReadDocument(FixturePresence);
            Assert.Throws<ArgumentException>(() =>
                _ = WorkflowDocumentFile.BuildOutput(document, "{ not a document"),
                "a carry source that never parsed is refused, never scanned");
        }
    }
}
