#nullable enable

// T-W5.3-23 probe (lane-neutral EditMode rows): the PERSIST-03
// unsaved-buffer recovery design probe (SPEC §H7 item 3, §0.6 SG-17;
// coverage W5.3-R03/W5.3-R05). Each test measures one fact the evidence
// document quotes and records it as an UB row — the restart/store rows
// the -executeMethod scenarios (UnsavedBufferProbeEntry) produce live in
// UnsavedBufferProcessProbeTests. Ungated: the DocumentServices assembly
// compiles on both Editors, so these rows are measured on 6000.0.67f1
// and 6000.5.11f1 alike. Test-only; creates and removes its own
// temporary files.
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using UnityEditor;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    /// <summary>Lane-neutral measurements the buffer-design evidence
    /// document quotes: what the session keeps in memory only, and which
    /// candidate stores are writable/readable in-session.</summary>
    internal sealed class UnsavedBufferProbeTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveUbSessionTests"));
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            Directory.CreateDirectory(_dir);
            if (File.Exists(Ub.ExecStateFile))
            {
                File.Delete(Ub.ExecStateFile);
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
            if (Directory.Exists(Ub.LibraryProbeDir))
            {
                Directory.Delete(Ub.LibraryProbeDir, true);
            }
            Ub.CleanupTempAssets();
        }

        private static void Record(UbVerdict verdict)
        {
            Debug.Log(verdict.ToString());
            Assert.AreNotEqual("error", verdict.Verdict, verdict.Detail);
        }

        [Test]
        public void UB_Env_RecordsEditorIdentity()
        {
            var verdict = new UbVerdict(
                "env", "recorded", Ub.DescribeEnv());
            Debug.Log(verdict.ToString());
            StringAssert.Contains("unity=", verdict.Detail);
        }

        // The dirty buffer this ticket is about exists today ONLY as
        // managed memory: the edit session carries the edited immutable
        // document plus the dirty flag and owns no file handle, path or
        // store member. Measured: a controlled edit flips IsDirty without
        // creating a file under either OpWeave store root.
        [Test]
        public void UB_Session_DirtyState_IsMemoryOnly()
        {
            var session = WorkflowDocumentSession.Link(Document(), "baseline01");
            Assert.IsFalse(session.IsDirty);
            var intentDir = new JsonSaveCoordinator(Ub.ProjectRoot)
                .IntentDirectory;
            var libraryBefore = CensusOrAbsent(Ub.LibraryProbeDir) +
                " | " + CensusOrAbsent(intentDir);

            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Title = "Edited in memory";
            var edit = session.ApplyReplacement(data);
            Assert.IsTrue(edit.Applied);
            Assert.IsTrue(session.IsDirty,
                "the controlled edit must mark the session dirty");

            var libraryAfter = CensusOrAbsent(Ub.LibraryProbeDir) +
                " | " + CensusOrAbsent(intentDir);
            Assert.AreEqual(libraryBefore, libraryAfter,
                "an in-memory edit must not write to any OpWeave store");
            Record(new UbVerdict(
                "session-dirty-memory", "recorded",
                "IsDirty flipped with zero files under Library/OpWeaveUbProbe " +
                "or " + intentDir + ": " + libraryAfter));
        }

        // The session's own dirty semantics the buffer design composes
        // with: a linked session opens clean, a controlled edit marks it
        // dirty, MarkSynced returns it clean against the new baseline.
        [Test]
        public void UB_Session_IsDirty_TracksBaseline()
        {
            var session = WorkflowDocumentSession.Link(Document(), "baseline02");
            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Title = "Edited";
            session.ApplyReplacement(data);
            Assert.IsTrue(session.IsDirty);
            session.MarkSynced();
            Assert.IsFalse(session.IsDirty);
            Record(new UbVerdict(
                "session-dirty-semantics", "recorded",
                "Link=clean, ApplyReplacement=dirty, MarkSynced=clean — " +
                "the in-session dirty flag is revision-bound, not file-bound"));
        }

        // SessionState: the session-bound managed channel — measured here
        // for the same-session guarantee only; the restart rows come from
        // the verify-session child.
        [Test]
        public void UB_SessionState_RoundTripsInSession()
        {
            SessionState.SetString(Ub.SessionStateKey, "payload-ø-12345");
            var read = SessionState.GetString(Ub.SessionStateKey, "");
            SessionState.EraseString(Ub.SessionStateKey);
            Assert.AreEqual("payload-ø-12345", read);
            Record(new UbVerdict(
                "session-state-roundtrip", "recorded",
                "SessionState.SetString/GetString round-trips in-session; " +
                "restart durability is the verify-session child's row"));
        }

        // The Library/OpWeaveUbProbe store: project-local, outside Assets
        // (never imported, never versioned) — write/read/delete measured.
        [Test]
        public void UB_LibraryStore_WriteReadDelete()
        {
            Directory.CreateDirectory(Ub.LibraryProbeDir);
            var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 };
            File.WriteAllBytes(Ub.LibraryBufferFile, payload);
            CollectionAssert.AreEqual(
                payload, File.ReadAllBytes(Ub.LibraryBufferFile));
            Assert.IsFalse(
                Ub.LibraryProbeDir.Replace('\\', '/')
                    .Contains("/Assets/"),
                "the candidate store must live outside Assets");
            File.Delete(Ub.LibraryBufferFile);
            Record(new UbVerdict(
                "library-store", "recorded",
                "write/read/delete OK under " + Ub.LibraryProbeDir +
                " — no asset import, no versioned path"));
        }

        // The existing intent store's root: Library/OpWeave/jsonsync under
        // the project — the convention a buffer store would sit beside.
        [Test]
        public void UB_IntentStore_IsProjectLocalLibrary()
        {
            var dir = new JsonSaveCoordinator(Ub.ProjectRoot).IntentDirectory;
            var root = Ub.ProjectRoot.Replace('\\', '/');
            var rel = dir.Replace('\\', '/');
            Assert.IsTrue(
                rel.StartsWith(root + "/Library/OpWeave/",
                    StringComparison.Ordinal),
                "the intent store must be project-local: " + rel);
            Record(new UbVerdict(
                "intent-dir", "recorded",
                "JsonSaveCoordinator.IntentDirectory = " + rel));
        }

        private static WorkflowDocument Document() =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.ubprobe",
                Title = "Probe",
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
                Extensions = new Dictionary<string, JToken>(),
            }).Value!;

        private static string CensusOrAbsent(string dir) => Ub.Census(dir);
    }
}
