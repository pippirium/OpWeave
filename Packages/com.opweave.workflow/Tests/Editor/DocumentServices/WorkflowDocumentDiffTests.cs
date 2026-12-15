#nullable enable

// T-W5.3-21 [Edit] tests (SPEC §H7 item 3, §A3, §A4, §A8, §0.6 SG-17) —
// local:T-W5.3-21:semantic-diff-golden-corpus: the golden corpus below
// exercises every change category — node, edge, input, output, layout,
// metadata, tag, extension, unknown-member and member-presence — and
// asserts the exact classified sequence, paths, node scoping and the
// masked values a redacted summary may carry.
// local:T-W5.3-21:semantic-diff-determinism: repeated comparisons and
// reordered serializations of the same documents produce byte-identical
// summaries, and secret-shaped fixture content never survives into a
// summary unmasked.

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class WorkflowDocumentDiffTests
    {
        // The golden base document: one element or member for every
        // classification the diff reports, including content the document
        // model could never hold (the root "vendor" member, an input's
        // "extra", a node's "mystery" and a layout's "weirdLayout") plus
        // the lexical states the member-presence axis tracks. Nodes
        // p1–p4 carry the §A4 no-policy pairs against the candidate's
        // policy objects: absent and null against "policy": {} classify
        // nothing, a null scalar yields only its presence transition and
        // a real timeout the granular presence + changed pair.
        private const string GoldenBase = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""wf"",
  ""title"": ""Old"",
  ""description"": null,
  ""tags"": [""ops""],
  ""inputs"": [
    { ""id"": ""i1"", ""type"": ""core.String"", ""required"": false },
    { ""id"": ""i2"", ""type"": ""core.String"", ""required"": true, ""description"": ""in2"" }
  ],
  ""outputs"": [
    { ""id"": ""o1"", ""from"": { ""node"": ""n1"", ""port"": ""out"" }, ""description"": ""out1"" }
  ],
  ""nodes"": [
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1,
      ""parameters"": { ""a"": 1, ""b"": 2 }, ""label"": ""old label"",
      ""policy"": { ""timeoutSeconds"": 30 } },
    { ""id"": ""n2"", ""operation"": ""test.op"", ""version"": 1, ""parameters"": {} },
    { ""id"": ""gone"", ""operation"": ""test.op"", ""version"": 1 },
    { ""id"": ""p1"", ""operation"": ""test.op"", ""version"": 1 },
    { ""id"": ""p2"", ""operation"": ""test.op"", ""version"": 1, ""policy"": null },
    { ""id"": ""p3"", ""operation"": ""test.op"", ""version"": 1,
      ""policy"": { ""timeoutSeconds"": null } },
    { ""id"": ""p4"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": [
    { ""from"": ""n1"", ""to"": ""n2"" },
    { ""from"": ""n1"", ""to"": ""gone"", ""fromPort"": ""reject"" }
  ],
  ""dataEdges"": [
    { ""from"": { ""node"": ""n1"", ""port"": ""r"" }, ""to"": { ""node"": ""n2"", ""port"": ""in"" } }
  ],
  ""inputBindings"": [
    { ""fromInput"": ""i1"", ""to"": { ""node"": ""n1"", ""port"": ""a"" } }
  ],
  ""layout"": {
    ""nodes"": { ""n1"": { ""x"": 1, ""y"": 2 }, ""n2"": { ""x"": 3, ""y"": 4 } },
    ""notes"": [ { ""id"": ""note1"", ""x"": 0, ""y"": 0, ""text"": ""hello"" } ]
  },
  ""x-ext"": { ""v"": 1 },
  ""x-old"": true,
  ""vendor"": { ""weird"": 1 }
}";

        private const string GoldenCandidate = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""wf"",
  ""title"": ""New"",
  ""description"": ""desc"",
  ""tags"": [""ops"", ""new""],
  ""inputs"": [
    { ""id"": ""i1"", ""type"": ""core.String"", ""required"": true,
      ""description"": ""newd"", ""extra"": 1 },
    { ""id"": ""i3"", ""type"": ""core.Int"", ""required"": false }
  ],
  ""outputs"": [],
  ""nodes"": [
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 2,
      ""parameters"": { ""a"": 1, ""c"": 3 }, ""label"": ""old label"",
      ""policy"": { ""timeoutSeconds"": null, ""maxAttempts"": 2 } },
    { ""id"": ""n2"", ""operation"": ""test.op"", ""version"": 1,
      ""parameters"": null, ""mystery"": ""yes"" },
    { ""id"": ""added"", ""operation"": ""test.op"", ""version"": 1 },
    { ""id"": ""p1"", ""operation"": ""test.op"", ""version"": 1, ""policy"": {} },
    { ""id"": ""p2"", ""operation"": ""test.op"", ""version"": 1, ""policy"": {} },
    { ""id"": ""p3"", ""operation"": ""test.op"", ""version"": 1 },
    { ""id"": ""p4"", ""operation"": ""test.op"", ""version"": 1,
      ""policy"": { ""timeoutSeconds"": 5 } }
  ],
  ""controlEdges"": [
    { ""from"": ""n1"", ""to"": ""n2"", ""fromPort"": ""next"" }
  ],
  ""dataEdges"": null,
  ""inputBindings"": [
    { ""fromInput"": ""i1"", ""to"": { ""node"": ""added"", ""port"": ""a"" } }
  ],
  ""layout"": {
    ""nodes"": { ""n1"": { ""x"": 9, ""y"": 2 }, ""added"": { ""x"": 0, ""y"": 0 } },
    ""notes"": [
      { ""id"": ""note1"", ""x"": 0, ""y"": 0, ""text"": ""bye"" },
      { ""id"": ""n2"", ""x"": 1, ""y"": 1, ""text"": ""n"" }
    ],
    ""weirdLayout"": 1
  },
  ""x-ext"": { ""v"": 2 },
  ""x-new"": ""added"",
  ""vendor"": { ""weird"": 2 }
}";

        // The §A2 presence states, rotated so every tracked member takes a
        // different transition: title null→value, description value→null,
        // tags empty→null, inputs empty→absent, dataEdges null→empty and
        // inputBindings value→null.
        private const string PresenceBase = @"{
  ""schemaVersion"": ""1.0"", ""id"": ""w"",
  ""title"": null, ""description"": ""x"",
  ""tags"": [], ""inputs"": [],
  ""dataEdges"": null,
  ""inputBindings"": [ { ""fromInput"": ""i"", ""to"": { ""node"": ""n"", ""port"": ""p"" } } ]
}";

        private const string PresenceCandidate = @"{
  ""schemaVersion"": ""1.0"", ""id"": ""w"",
  ""title"": ""t"", ""description"": null,
  ""tags"": null,
  ""dataEdges"": [],
  ""inputBindings"": null
}";

        // A semantically identical serialization: member order, element
        // order and the lexical forms the §A4 normalization collapses
        // (omitted vs explicit "next" fromPort, "policy": null vs absent,
        // no-policy vs the empty "policy": {} object, tag order) all
        // change; nothing classified may come out.
        private const string EquivalentBase = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""w"",
  ""tags"": [""a"", ""b""],
  ""nodes"": [
    { ""id"": ""n"", ""operation"": ""op"", ""version"": 1, ""parameters"": { ""p"": 1 }, ""policy"": null },
    { ""id"": ""m"", ""operation"": ""op"", ""version"": 1 },
    { ""id"": ""e1"", ""operation"": ""op"", ""version"": 1 },
    { ""id"": ""e2"", ""operation"": ""op"", ""version"": 1, ""policy"": null }
  ],
  ""controlEdges"": [ { ""from"": ""n"", ""to"": ""m"" } ],
  ""layout"": { ""nodes"": { ""n"": { ""x"": 1, ""y"": 2 }, ""m"": { ""x"": 3, ""y"": 4 } }, ""notes"": [] }
}";

        private const string EquivalentCandidate = @"{
  ""layout"": { ""notes"": [], ""nodes"": { ""m"": { ""x"": 3, ""y"": 4 }, ""n"": { ""x"": 1, ""y"": 2 } } },
  ""controlEdges"": [ { ""to"": ""m"", ""from"": ""n"", ""fromPort"": ""next"" } ],
  ""nodes"": [
    { ""operation"": ""op"", ""id"": ""m"", ""version"": 1 },
    { ""version"": 1, ""parameters"": { ""p"": 1 }, ""id"": ""n"", ""operation"": ""op"" },
    { ""id"": ""e1"", ""operation"": ""op"", ""version"": 1, ""policy"": {} },
    { ""id"": ""e2"", ""operation"": ""op"", ""version"": 1, ""policy"": {} }
  ],
  ""tags"": [""b"", ""a""],
  ""id"": ""w"",
  ""schemaVersion"": ""1.0""
}";

        // A document carrying every secret shape the §F6 mask recognizes:
        // a credential-named parameter (twice, changed and inside a
        // removed element), a credential member inside an object value, a
        // URL userinfo and an x-* member whose name is a credential key.
        private const string SecretBase = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""w"",
  ""nodes"": [
    { ""id"": ""n"", ""operation"": ""op"", ""version"": 1,
      ""parameters"": {
        ""password"": ""hunter2"",
        ""cfg"": { ""api_key"": ""k123"", ""note"": ""ok"" },
        ""endpoint"": ""https://user:pass@host/x""
      } },
    { ""id"": ""victim"", ""operation"": ""op"", ""version"": 1,
      ""parameters"": { ""password"": ""gone-secret"" } }
  ],
  ""x-secret"": { ""token"": ""abc123"" }
}";

        private const string SecretCandidate = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""w"",
  ""nodes"": [
    { ""id"": ""n"", ""operation"": ""op"", ""version"": 1,
      ""parameters"": {
        ""password"": ""hunter3"",
        ""cfg"": { ""api_key"": ""k999"", ""note"": ""ok"" },
        ""endpoint"": ""https://host/x""
      } }
  ],
  ""x-secret"": { ""token"": ""def456"" }
}";

        private static string Describe(DocumentChange change) =>
            string.Join("|", new[]
            {
                WorkflowDocumentDiff.CategoryName(change.Category),
                WorkflowDocumentDiff.KindName(change.Kind),
                change.Path,
                change.NodeId ?? string.Empty,
            });

        private static string[] DescribeAll(DocumentDiffResult result)
        {
            var lines = new List<string>();
            foreach (var change in result.Changes)
            {
                lines.Add(Describe(change));
            }
            return lines.ToArray();
        }

        [Test]
        public void IdenticalDocumentsReportNoChanges()
        {
            var result = WorkflowDocumentDiff.Compare(GoldenBase, GoldenBase);

            Assert.IsTrue(result.Compared);
            Assert.AreEqual(DocumentDiffSide.Parsed, result.BaseSide);
            Assert.AreEqual(DocumentDiffSide.Parsed, result.CandidateSide);
            Assert.IsEmpty(result.Changes);
        }

        [Test]
        public void SemanticallyEquivalentSerializationsReportNoChanges()
        {
            var result = WorkflowDocumentDiff.Compare(EquivalentBase, EquivalentCandidate);

            Assert.IsTrue(result.Compared);
            Assert.IsEmpty(
                result.Changes,
                "Key order, element order, omitted-vs-explicit \"next\" " +
                "fromPort, tag order, \"policy\": null vs absent and " +
                "no-policy vs the empty \"policy\": {} object are all the " +
                "same §A4 semantics and must classify no change.");
        }

        [Test]
        public void GoldenCorpusClassifiesEveryCategoryInStableOrder()
        {
            var result = WorkflowDocumentDiff.Compare(GoldenBase, GoldenCandidate);

            Assert.IsTrue(result.Compared);
            Assert.AreEqual(
                new[]
                {
                    "metadata|changed|$.title|",
                    "memberPresence|changed|$.description|",
                    "metadata|changed|$.description|",
                    "tag|added|$.tags[\"new\"]|",
                    "input|changed|$.inputs[i1].required|",
                    "memberPresence|changed|$.inputs[i1].description|",
                    "input|changed|$.inputs[i1].description|",
                    "unknownMember|added|$.inputs[i1].extra|",
                    "input|removed|$.inputs[i2]|",
                    "input|added|$.inputs[i3]|",
                    "memberPresence|changed|$.outputs|",
                    "output|removed|$.outputs[o1]|",
                    "node|added|$.nodes[added]|added",
                    "node|removed|$.nodes[gone]|gone",
                    "node|changed|$.nodes[n1].version|n1",
                    "node|removed|$.nodes[n1].parameters[b]|n1",
                    "node|added|$.nodes[n1].parameters[c]|n1",
                    "memberPresence|changed|$.nodes[n1].policy.timeoutSeconds|n1",
                    "node|changed|$.nodes[n1].policy.timeoutSeconds|n1",
                    "memberPresence|changed|$.nodes[n1].policy.maxAttempts|n1",
                    "node|changed|$.nodes[n1].policy.maxAttempts|n1",
                    "memberPresence|changed|$.nodes[n2].parameters|n2",
                    "unknownMember|added|$.nodes[n2].mystery|n2",
                    "memberPresence|changed|$.nodes[p3].policy.timeoutSeconds|p3",
                    "memberPresence|changed|$.nodes[p4].policy.timeoutSeconds|p4",
                    "node|changed|$.nodes[p4].policy.timeoutSeconds|p4",
                    "edge|removed|$.controlEdges[n1->gone:reject]|",
                    "memberPresence|changed|$.dataEdges|",
                    "edge|removed|$.dataEdges[n1.r->n2.in]|",
                    "edge|added|$.inputBindings[i1->added.a]|",
                    "edge|removed|$.inputBindings[i1->n1.a]|",
                    "layout|added|$.layout.nodes[added]|added",
                    "layout|changed|$.layout.nodes[n1]|n1",
                    "layout|removed|$.layout.nodes[n2]|n2",
                    "layout|added|$.layout.notes[n2]|",
                    "layout|changed|$.layout.notes[note1]|",
                    "unknownMember|added|$.layout.weirdLayout|",
                    "extension|changed|$.x-ext|",
                    "extension|added|$.x-new|",
                    "extension|removed|$.x-old|",
                    "unknownMember|changed|$.vendor|",
                },
                DescribeAll(result));

            // The change axis: entries that remove or replace content carry
            // the base value, additions carry the candidate's, and a
            // member-presence entry carries the two state names — never
            // document content.
            var title = result.Changes[0];
            Assert.AreEqual("Old", (string)title.From!);
            Assert.AreEqual("New", (string)title.To!);

            var descriptionPresence = result.Changes[1];
            Assert.AreEqual("null", (string)descriptionPresence.From!);
            Assert.AreEqual("nonEmpty", (string)descriptionPresence.To!);

            var description = result.Changes[2];
            Assert.IsNull(description.From);
            Assert.AreEqual("desc", (string)description.To!);

            var removedNode = result.Changes[13];
            Assert.IsTrue(removedNode.From is JObject);
            Assert.IsNull(removedNode.To);
        }

        [Test]
        public void PresenceVariantsClassifyEveryTrackedTransition()
        {
            var result = WorkflowDocumentDiff.Compare(PresenceBase, PresenceCandidate);

            Assert.IsTrue(result.Compared);
            Assert.AreEqual(
                new[]
                {
                    "memberPresence|changed|$.title|",
                    "metadata|changed|$.title|",
                    "memberPresence|changed|$.description|",
                    "metadata|changed|$.description|",
                    "memberPresence|changed|$.tags|",
                    "memberPresence|changed|$.inputs|",
                    "memberPresence|changed|$.dataEdges|",
                    "memberPresence|changed|$.inputBindings|",
                    "edge|removed|$.inputBindings[i->n.p]|",
                },
                DescribeAll(result));

            var states = new List<string>();
            foreach (var change in result.Changes)
            {
                if (change.Category == DocumentChangeCategory.MemberPresence)
                {
                    states.Add((string)change.From! + "->" + (string)change.To!);
                }
            }
            Assert.AreEqual(
                new[]
                {
                    "null->nonEmpty",   // title
                    "nonEmpty->null",   // description
                    "empty->null",      // tags
                    "empty->absent",    // inputs
                    "null->empty",      // dataEdges
                    "nonEmpty->null",   // inputBindings
                },
                states.ToArray());
        }

        [Test]
        public void RepeatedAndReorderedComparisonsAreByteIdentical()
        {
            var reference = WorkflowDocumentDiff.Compare(GoldenBase, GoldenCandidate);
            var summary = reference.ToSummaryJson();

            for (var i = 0; i < 3; i++)
            {
                Assert.AreEqual(
                    summary,
                    WorkflowDocumentDiff.Compare(GoldenBase, GoldenCandidate).ToSummaryJson(),
                    "repetition " + i + " changed the serialized summary");
            }

            // The same documents under a different member order: the
            // classification and its serialization cannot move.
            var shuffledBase = @"{
  ""x-ext"": { ""v"": 1 }, ""x-old"": true, ""vendor"": { ""weird"": 1 },
  ""schemaVersion"": ""1.0"", ""description"": null, ""id"": ""wf"", ""title"": ""Old"",
  ""layout"": {
    ""notes"": [ { ""text"": ""hello"", ""y"": 0, ""x"": 0, ""id"": ""note1"" } ],
    ""nodes"": { ""n2"": { ""y"": 4, ""x"": 3 }, ""n1"": { ""x"": 1, ""y"": 2 } }
  },
  ""inputBindings"": [
    { ""to"": { ""port"": ""a"", ""node"": ""n1"" }, ""fromInput"": ""i1"" } ],
  ""dataEdges"": [
    { ""to"": { ""node"": ""n2"", ""port"": ""in"" }, ""from"": { ""port"": ""r"", ""node"": ""n1"" } } ],
  ""controlEdges"": [
    { ""fromPort"": ""reject"", ""from"": ""n1"", ""to"": ""gone"" },
    { ""to"": ""n2"", ""from"": ""n1"" } ],
  ""nodes"": [
    { ""version"": 1, ""id"": ""gone"", ""operation"": ""test.op"" },
    { ""operation"": ""test.op"", ""id"": ""n1"", ""label"": ""old label"",
      ""parameters"": { ""b"": 2, ""a"": 1 }, ""version"": 1,
      ""policy"": { ""timeoutSeconds"": 30 } },
    { ""parameters"": {}, ""id"": ""n2"", ""version"": 1, ""operation"": ""test.op"" },
    { ""id"": ""p4"", ""operation"": ""test.op"", ""version"": 1 },
    { ""operation"": ""test.op"", ""version"": 1, ""id"": ""p2"", ""policy"": null },
    { ""id"": ""p3"", ""version"": 1, ""operation"": ""test.op"",
      ""policy"": { ""timeoutSeconds"": null } },
    { ""id"": ""p1"", ""operation"": ""test.op"", ""version"": 1 } ],
  ""outputs"": [
    { ""description"": ""out1"", ""from"": { ""port"": ""out"", ""node"": ""n1"" }, ""id"": ""o1"" } ],
  ""inputs"": [
    { ""required"": true, ""id"": ""i2"", ""type"": ""core.String"", ""description"": ""in2"" },
    { ""type"": ""core.String"", ""required"": false, ""id"": ""i1"" } ],
  ""tags"": [""ops""]
}";
            var shuffled =
                WorkflowDocumentDiff.Compare(shuffledBase, GoldenCandidate);
            Assert.AreEqual(
                summary, shuffled.ToSummaryJson(),
                "member order of the base text changed the serialized summary");

            // The summary is itself canonical JSON: machine-readable, keyed
            // ordinally, carrying only masked content.
            var parsed = JObject.Parse(summary);
            Assert.AreEqual("parsed", (string)parsed["base"]!);
            Assert.AreEqual("parsed", (string)parsed["candidate"]!);
            Assert.IsTrue((bool)parsed["compared"]!);
            Assert.AreEqual(
                reference.Changes.Count, ((JArray)parsed["changes"]!).Count);
            var first = (JObject)((JArray)parsed["changes"]!)[0]!;
            Assert.AreEqual("metadata", (string)first["category"]!);
            Assert.AreEqual("changed", (string)first["kind"]!);
            Assert.AreEqual("$.title", (string)first["path"]!);
            Assert.AreEqual("Old", (string)first["from"]!);
            Assert.AreEqual("New", (string)first["to"]!);
        }

        [Test]
        public void SecretsNeverReachTheSummary()
        {
            var result = WorkflowDocumentDiff.Compare(SecretBase, SecretCandidate);

            Assert.IsTrue(result.Compared);
            var summary = result.ToSummaryJson();
            StringAssert.Contains("\"***\"", summary);
            StringAssert.DoesNotContain("hunter2", summary);
            StringAssert.DoesNotContain("hunter3", summary);
            StringAssert.DoesNotContain("gone-secret", summary);
            StringAssert.DoesNotContain("k123", summary);
            StringAssert.DoesNotContain("k999", summary);
            StringAssert.DoesNotContain("abc123", summary);
            StringAssert.DoesNotContain("def456", summary);
            StringAssert.DoesNotContain("user:pass@", summary);

            // A credential-named parameter reports only the mask; a
            // credential member inside an object value reports the object
            // with that member collapsed; a credential-named extension is
            // masked by its member name.
            var password = FindChange(result, "$.nodes[n].parameters[password]");
            Assert.IsNotNull(password);
            Assert.AreEqual("***", (string)password!.From!);
            Assert.AreEqual("***", (string)password.To!);

            var cfg = FindChange(result, "$.nodes[n].parameters[cfg]");
            Assert.IsNotNull(cfg);
            Assert.AreEqual("***", (string)((JObject)cfg!.From!)["api_key"]!);
            Assert.AreEqual("ok", (string)((JObject)cfg.From!)["note"]!);

            var extension = FindChange(result, "$.x-secret");
            Assert.IsNotNull(extension);
            Assert.AreEqual("***", (string)extension!.From!);
            Assert.AreEqual("***", (string)extension.To!);
        }

        [Test]
        public void CredentialTextInIdentityStringsNeverReachesTheSummary()
        {
            var result = WorkflowDocumentDiff.Compare(
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\" }",
                "{ \"schemaVersion\": \"1.0\", \"id\": \"w\", " +
                    "\"nodes\": [ { \"id\": \"https://user:pass@host/node\", " +
                    "\"operation\": \"op\", \"version\": 1 } ], " +
                    "\"x-https://user:pass@host/member\": 1 }");
            Assert.IsTrue(result.Compared);

            var summary = result.ToSummaryJson();

            StringAssert.DoesNotContain("user:pass", summary);
            StringAssert.Contains("https://***@host/node", summary);
            StringAssert.Contains("x-https://***@host/member", summary);
        }

        [Test]
        public void UnreadableSidesReportStateWithoutThrowing()
        {
            var broken = WorkflowDocumentDiff.Compare("{ not json", GoldenCandidate);
            Assert.AreEqual(DocumentDiffSide.Unreadable, broken.BaseSide);
            Assert.AreEqual(DocumentDiffSide.Parsed, broken.CandidateSide);
            Assert.IsFalse(broken.Compared);
            Assert.IsEmpty(broken.Changes);

            var nonObject = WorkflowDocumentDiff.Compare(GoldenBase, "[1,2]");
            Assert.AreEqual(DocumentDiffSide.Parsed, nonObject.BaseSide);
            Assert.AreEqual(DocumentDiffSide.Unreadable, nonObject.CandidateSide);
            Assert.IsFalse(nonObject.Compared);

            var both = WorkflowDocumentDiff.Compare("not json {", "{bad");
            Assert.IsFalse(both.Compared);
            var parsed = JObject.Parse(broken.ToSummaryJson());
            Assert.AreEqual("unreadable", (string)parsed["base"]!);
            Assert.AreEqual("parsed", (string)parsed["candidate"]!);
            Assert.IsFalse((bool)parsed["compared"]!);
        }

        [Test]
        public void TokenAndDocumentOverloadsClassifyTheSameChanges()
        {
            var byText = WorkflowDocumentDiff.Compare(GoldenBase, GoldenCandidate);
            var byToken = WorkflowDocumentDiff.Compare(
                JObject.Parse(GoldenBase), JObject.Parse(GoldenCandidate));

            Assert.AreEqual(DescribeAll(byText), DescribeAll(byToken));
            Assert.AreEqual(byText.ToSummaryJson(), byToken.ToSummaryJson());

            var baseDoc = WorkflowSerializer.Read(GoldenBase).Value!;
            var candidateDoc = WorkflowSerializer.Read(GoldenCandidate).Value!;
            var byDocument = WorkflowDocumentDiff.Compare(baseDoc, candidateDoc);

            // The serialized model cannot hold the unknown members the
            // text-level pass sees, so the document overload's diff is the
            // same classification minus the unknown-member entries.
            var expected = new List<string>();
            foreach (var line in DescribeAll(byText))
            {
                if (!line.StartsWith("unknownMember|", StringComparison.Ordinal))
                {
                    expected.Add(line);
                }
            }
            Assert.AreEqual(expected.ToArray(), DescribeAll(byDocument));
        }

        [Test]
        public void NullArgumentsThrow()
        {
            Assert.Throws<ArgumentNullException>(
                () => WorkflowDocumentDiff.Compare((string)null!, "{}"));
            Assert.Throws<ArgumentNullException>(
                () => WorkflowDocumentDiff.Compare("{}", (string)null!));
            Assert.Throws<ArgumentNullException>(
                () => WorkflowDocumentDiff.Compare((JToken)null!, JValue.CreateNull()));
            Assert.Throws<ArgumentNullException>(
                () => WorkflowDocumentDiff.Compare(
                    (WorkflowDocument)null!, (WorkflowDocument)null!));
        }

        private static DocumentChange? FindChange(DocumentDiffResult result, string path)
        {
            foreach (var change in result.Changes)
            {
                if (change.Path == path)
                {
                    return change;
                }
            }
            return null;
        }
    }
}
