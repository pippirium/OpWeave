#nullable enable

// T-W5.3-17 [Edit] tests (SPEC §H7 item 3, §0.6 SG-17): the immutable
// WorkflowDocument edit-session seam — controlled edits adopt a new
// immutable document, unknown x-* and non-owned members survive, the
// sync baseline tracks publish/reload, and the publishable output keeps
// the byte-exact carry.
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class WorkflowDocumentSessionTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocumentSessionTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        private static WorkflowDocument Document(
            string id = "workflow.test", string title = "Test",
            Dictionary<string, JToken>? extensions = null) =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = id,
                Title = title,
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
                Extensions = extensions,
            }).Value!;

        // ── Lifecycle ─────────────────────────────────────────────────

        [Test]
        public void Create_UnlinkedSession_IsDirtyAndNotLinked()
        {
            var session = WorkflowDocumentSession.Create(Document());
            Assert.IsFalse(session.IsLinked);
            Assert.IsTrue(session.IsDirty);
            Assert.IsNull(session.Baseline);
            Assert.IsNull(session.BaselineBytesHash);
        }

        [Test]
        public void Link_SessionStartsClean()
        {
            var document = Document();
            var session = WorkflowDocumentSession.Link(document, "abc123");
            Assert.IsTrue(session.IsLinked);
            Assert.IsFalse(session.IsDirty);
            Assert.AreSame(document, session.Baseline);
            Assert.AreEqual("abc123", session.BaselineBytesHash);
        }

        [Test]
        public void Load_DiskRead_OpensSyncedSession()
        {
            var path = Path.Combine(_dir, "doc.json");
            var document = Document();
            File.WriteAllBytes(
                path, WorkflowDocumentFile.BuildOutput(document, null).Bytes);
            var session = WorkflowDocumentSession.Load(
                WorkflowDocumentFile.Read(path));
            Assert.IsNotNull(session);
            Assert.IsTrue(session!.IsLinked);
            Assert.IsFalse(session.IsDirty);
            Assert.AreSame(session.Document, session.Baseline);
            Assert.IsNotNull(session.BaselineBytesHash);
        }

        [Test]
        public void Load_AbsentOrInvalidRead_ReturnsNull()
        {
            Assert.IsNull(WorkflowDocumentSession.Load(
                WorkflowDocumentFile.Read(Path.Combine(_dir, "none.json"))));
            var path = Path.Combine(_dir, "bad.json");
            File.WriteAllText(path, "{ broken");
            Assert.IsNull(WorkflowDocumentSession.Load(
                WorkflowDocumentFile.Read(path)));
        }

        // ── Controlled edits ──────────────────────────────────────────

        [Test]
        public void ApplyReplacement_AdoptsNewImmutableDocument()
        {
            var extensions = new Dictionary<string, JToken>
            {
                ["x-keeper"] = new JObject { ["survives"] = true },
            };
            var session = WorkflowDocumentSession.Create(
                Document(extensions: extensions));
            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Title = "Edited";
            var edit = session.ApplyReplacement(data);
            Assert.IsTrue(edit.Applied);
            Assert.IsFalse(edit.NoOp);
            Assert.AreSame(edit.Document, session.Document);
            Assert.AreEqual("Edited", session.Document.Title);
            Assert.IsTrue(
                session.Document.Extensions["x-keeper"]
                    .ToToken()["survives"]!.Value<bool>(),
                "the unknown x-* member survived the controlled edit");
            Assert.IsTrue(session.ValidationStale,
                "an adopted edit invalidates the last validation");
        }

        [Test]
        public void ApplyReplacement_NodeParameterAndLayoutPosition_Change()
        {
            // The ticket's required coverage: a valid controlled
            // replacement that changes a node parameter and a layout
            // position — the replacement composes through ToData so the
            // node's other members survive untouched.
            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "n1",
                        Operation = "test.op",
                        Version = 1,
                        Parameters = new Dictionary<string, JToken>
                        {
                            ["p"] = JValue.FromObject("old"),
                        },
                        Label = "original",
                    },
                },
                ControlEdges = new List<ControlEdge>(),
                Layout = new LayoutInfo(
                    new Dictionary<string, LayoutNodePosition>
                    {
                        ["n1"] = new LayoutNodePosition(10, 20),
                    },
                    new List<LayoutNote>()),
            }).Value!;
            var session = WorkflowDocumentSession.Create(document);
            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Nodes![0].Parameters!["p"] = JValue.FromObject("new");
            data.Layout = new LayoutInfo(
                new Dictionary<string, LayoutNodePosition>
                {
                    ["n1"] = new LayoutNodePosition(300, 400),
                },
                new List<LayoutNote>());
            var edit = session.ApplyReplacement(data);
            Assert.IsTrue(edit.Applied);
            var node = session.Document.Nodes[0];
            Assert.AreEqual("new", node.Parameters["p"].ToToken()!.Value<string>(),
                "the controlled replacement changed the node parameter");
            Assert.AreEqual("original", node.Label,
                "untouched node members survive the replacement");
            Assert.AreEqual(300, session.Document.Layout!.Nodes["n1"].X);
            Assert.AreEqual(400, session.Document.Layout!.Nodes["n1"].Y);
        }

        [Test]
        public void ApplyReplacement_IdenticalData_IsNoOp()
        {
            var session = WorkflowDocumentSession.Create(Document());
            var edit = session.ApplyReplacement(
                WorkflowDocumentSession.ToData(session.Document));
            Assert.IsFalse(edit.Applied);
            Assert.IsTrue(edit.NoOp);
        }

        [Test]
        public void ApplyReplacement_InvalidData_RejectedSessionUntouched()
        {
            var session = WorkflowDocumentSession.Create(Document());
            var before = session.Document;
            var data = WorkflowDocumentSession.ToData(before);
            data.Nodes = null;
            var edit = session.ApplyReplacement(data);
            Assert.IsTrue(edit.Rejected);
            Assert.IsNotEmpty(edit.Diagnostics);
            Assert.AreSame(before, session.Document,
                "a rejected edit never mutates the session");
        }

        // ── Sync baseline ─────────────────────────────────────────────

        [Test]
        public void MarkSynced_MovesBaselineToCurrent()
        {
            var session = WorkflowDocumentSession.Create(Document());
            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Title = "Synced";
            session.ApplyReplacement(data);
            Assert.IsTrue(session.IsDirty);
            session.MarkSynced("feedface");
            Assert.IsFalse(session.IsDirty);
            Assert.AreSame(session.Document, session.Baseline);
            Assert.AreEqual("feedface", session.BaselineBytesHash);
        }

        [Test]
        public void MarkValidated_ClearsStaleFlag()
        {
            var session = WorkflowDocumentSession.Create(Document());
            Assert.IsTrue(session.ValidationStale);
            session.MarkValidated();
            Assert.IsFalse(session.ValidationStale);
        }

        // ── Publishable output ────────────────────────────────────────

        [Test]
        public void PrepareOutput_CarriesSourceByteExactly()
        {
            // The session's document carries its x-* members in
            // Extensions: the publishable output emits the member and
            // keeps the carry source's raw member text — a carry-only
            // member the document does not carry is never materialized.
            var session = WorkflowDocumentSession.Create(Document(
                extensions: new Dictionary<string, JToken>
                {
                    ["x-note"] = new JValue("kept"),
                }));
            var canonical = session.PrepareOutput(null);
            // The same value written with an escape the canonical writer
            // would never produce — the carry keeps the raw member value.
            var carry = canonical.Text.Replace(
                "\"x-note\": \"kept\"",
                "\"x-note\": \"\\u006bept\"");
            Assert.AreNotEqual(carry, canonical.Text,
                "the reformatted member changed the carry source");
            var output = session.PrepareOutput(carry);
            Assert.IsTrue(output.Text.Contains("\"x-note\": \"\\u006bept\""),
                "the publishable output carries the non-owned member byte-exactly");
        }

        [Test]
        public void GuiOwnedHash_TracksCurrentDocument()
        {
            var session = WorkflowDocumentSession.Create(Document());
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(session.Document),
                session.GuiOwnedHash);
        }
    }
}
