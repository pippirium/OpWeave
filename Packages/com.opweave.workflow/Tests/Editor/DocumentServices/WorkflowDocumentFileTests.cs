#nullable enable

// T-W5.3-17 [Edit] tests (SPEC §H7 item 3, §0.6 SG-17): the moved file
// primitives of OpWeave.DocumentServices — the disk read representation,
// raw-byte/SHA-256 revision handling, the canonical+layout projection
// hash, byte-exact output carry, the publish primitives and the guarded
// SaveToFile with a document-producer merge. This assembly references no
// GTK type and carries no UNITY_6000_5_OR_NEWER constraint: it compiles
// on every supported Editor.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class WorkflowDocumentFileTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocumentServicesFileTests"));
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

        private string Write(WorkflowDocument document, string name)
        {
            var path = Path.Combine(_dir, name);
            var bytes = WorkflowDocumentFile.BuildOutput(document, null).Bytes;
            File.WriteAllBytes(path, bytes);
            return path;
        }

        // ── DiskRead ───────────────────────────────────────────────────

        [Test]
        public void Read_AbsentFile_ReportsNotExists()
        {
            var disk = WorkflowDocumentFile.Read(Path.Combine(_dir, "none.json"));
            Assert.IsNull(disk.ErrorMessage);
            Assert.IsFalse(disk.Exists);
            Assert.IsNull(disk.ParsedDocument);
        }

        [Test]
        public void Read_InvalidJson_ParsedDocumentNullBytesHashPresent()
        {
            var path = Path.Combine(_dir, "bad.json");
            File.WriteAllText(path, "{ not a document");
            var raw = File.ReadAllBytes(path);
            var disk = WorkflowDocumentFile.Read(path);
            Assert.IsTrue(disk.Exists);
            Assert.IsNull(disk.ParsedDocument);
            Assert.IsNotNull(disk.Document);
            Assert.IsFalse(disk.Document!.Value.Ok);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(raw), disk.BytesHash);
        }

        [Test]
        public void Read_ValidDocument_ParsesAndHashesRawBytes()
        {
            var path = Write(Document(), "ok.json");
            var raw = File.ReadAllBytes(path);
            var disk = WorkflowDocumentFile.Read(path);
            Assert.IsTrue(disk.Exists);
            Assert.IsNull(disk.ErrorMessage);
            Assert.IsNotNull(disk.ParsedDocument);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(raw), disk.BytesHash,
                "the revision is the SHA-256 of the file's exact bytes");
            Assert.AreEqual(
                new UTF8Encoding(false).GetString(raw), disk.Text,
                "the carried text is the raw bytes decoded as UTF-8");
        }

        // ── GuiOwnedHash ───────────────────────────────────────────────

        [Test]
        public void GuiOwnedHash_SameDocument_Equal()
        {
            var a = Document();
            var b = Document();
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(a),
                WorkflowDocumentFile.GuiOwnedHash(b));
        }

        [Test]
        public void GuiOwnedHash_NonOwnedChangeMatches_OwnedChangeDiffers()
        {
            var baseline = Document();
            // A non-owned member (title) is not part of the GUI-owned
            // projection — the hash ignores it.
            var retitled = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = "Renamed",
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            }).Value!;
            Assert.AreEqual(
                WorkflowDocumentFile.GuiOwnedHash(baseline),
                WorkflowDocumentFile.GuiOwnedHash(retitled));

            // An owned change — a node — changes the projection.
            var withNode = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = "Test",
                Nodes = new List<NodeData>
                {
                    new NodeData
                    {
                        Id = "n1",
                        Operation = "core.start",
                        Version = 1,
                    },
                },
                ControlEdges = new List<ControlEdge>(),
            }).Value!;
            Assert.AreNotEqual(
                WorkflowDocumentFile.GuiOwnedHash(baseline),
                WorkflowDocumentFile.GuiOwnedHash(withNode));
        }

        // ── BuildOutput byte-exact carry ──────────────────────────────

        [Test]
        public void BuildOutput_CarriesNonOwnedMembersByteExactly()
        {
            // The unknown member is modelled content: the document
            // carries its x-* members in Extensions, so the writer emits
            // it and the carry keeps the raw member text. A carry-only
            // member the merged document does not carry is never
            // materialized — the carry preserves bytes, it never
            // reintroduces stale content.
            var document = Document(extensions: new Dictionary<string, JToken>
            {
                ["x-custom"] = new JObject { ["kept"] = true },
            });
            var canonical = WorkflowDocumentFile.BuildOutput(document, null);
            // A carry source whose x-* member has a layout the canonical
            // writer would never produce — the carry must keep the raw
            // member text, not reformat it.
            var carry = canonical.Text.Replace(
                "\"x-custom\": {\"kept\":true}",
                "\"x-custom\": {\n    \"kept\":  true\n  }");
            Assert.AreNotEqual(carry, canonical.Text,
                "the reformatted member changed the carry source");
            var output = WorkflowDocumentFile.BuildOutput(document, carry);
            Assert.IsTrue(output.Text.Contains("\"x-custom\""),
                "the unknown member survives the write");
            Assert.IsTrue(output.Text.Contains("\"kept\":  true"),
                "the member's raw text is carried byte-exactly");
        }

        // ── PublishCreate / PublishReplace ────────────────────────────

        [Test]
        public void PublishCreate_AbsentThenPresent_FirstWritesSecondRefuses()
        {
            var path = Path.Combine(_dir, "create.json");
            var output = WorkflowDocumentFile.BuildOutput(Document(), null);
            var first = WorkflowDocumentFile.PublishCreate(path, output);
            Assert.IsTrue(first.Published);
            Assert.IsTrue(File.Exists(path));

            var second = WorkflowDocumentFile.PublishCreate(path, output);
            Assert.IsFalse(second.Published);
            Assert.AreEqual(DocumentPublishStatus.AlreadyExists, second.Status);
        }

        [Test]
        public void PublishReplace_MatchingBaseWrites_DriftedBaseRefuses()
        {
            var path = Write(Document(), "replace.json");
            var baseHash = JsonSaveCoordinator.Sha256Hex(
                File.ReadAllBytes(path));
            var output = WorkflowDocumentFile.BuildOutput(
                Document(title: "V2"), null);
            var published = WorkflowDocumentFile.PublishReplace(
                path, output, baseHash);
            Assert.IsTrue(published.Published);
            Assert.AreEqual(
                output.Bytes, File.ReadAllBytes(path));

            // A stale base hash never replaces — the race is reported.
            var stale = WorkflowDocumentFile.PublishReplace(
                path, output, baseHash);
            Assert.IsFalse(stale.Published);
            Assert.AreEqual(DocumentPublishStatus.ChangedSinceRead, stale.Status);
        }

        // ── Durable ordering + interruption injection (T-W5.3-19) ──────
        //
        // The ordered sequence every authoritative publish runs — write
        // → file fsync → atomic create/replace → directory-entry
        // durability (SPEC §H7 item 3) — proven by recording seams that
        // forward to the real primitives, and the fail-closed shape at
        // each injected fault point: an unproven step is never claimed
        // durable, a publish that landed without a proven entry is the
        // distinct DurabilityUnproven state the intent layer keeps
        // pending for the next operation's reconcile.

        [Test]
        public void PublishCreate_OrderedDurability_FsyncMoveDirSync()
        {
            var path = Path.Combine(_dir, "ordered-create.json");
            var output = WorkflowDocumentFile.BuildOutput(Document(), null);
            var sequence = new List<string>();
            WorkflowDocumentFile.FlushToDiskForTesting = stream =>
            {
                sequence.Add("fsync");
                stream.Flush(true);
            };
            WorkflowDocumentFile.DirectorySyncProbe = dir =>
            {
                sequence.Add("dirsync:" + dir);
                DurableRename.SyncDirectory(dir);
            };
            try
            {
                var result = WorkflowDocumentFile.PublishCreate(
                    path, output, _ => sequence.Add("move"));
                Assert.IsTrue(result.Published);
            }
            finally
            {
                WorkflowDocumentFile.FlushToDiskForTesting = null;
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            CollectionAssert.AreEqual(
                new[] { "fsync", "move", "dirsync:" + _dir }, sequence,
                "write → file fsync → atomic create → directory-entry durability");
            CollectionAssert.AreEqual(output.Bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void PublishReplace_OrderedDurability_FsyncReplaceDirSync()
        {
            AssertReplaceDurabilityOrder(injectTransientFailure: false);
        }

        [Test]
        public void PublishReplace_OrderedDurability_TransientRetry_FsyncReplaceDirSync()
        {
            AssertReplaceDurabilityOrder(injectTransientFailure: true);
        }

        private void AssertReplaceDurabilityOrder(bool injectTransientFailure)
        {
            var path = Write(Document(), "ordered-replace.json");
            var disk = WorkflowDocumentFile.Read(path);
            var output = WorkflowDocumentFile.BuildOutput(
                Document(title: "V2"), null);
            var sequence = new List<string>();
            var replaceAttempts = 0;
            WorkflowDocumentFile.FlushToDiskForTesting = stream =>
            {
                sequence.Add("fsync");
                stream.Flush(true);
            };
            WorkflowDocumentFile.DirectorySyncProbe = dir =>
            {
                sequence.Add("dirsync:" + dir);
                CollectionAssert.AreEqual(output.Bytes, File.ReadAllBytes(path),
                    "replacement bytes must already be present before directory sync");
                DurableRename.SyncDirectory(dir);
            };
            try
            {
                var result = WorkflowDocumentFile.PublishReplace(
                    path, output, disk.BytesHash!,
                    _ =>
                    {
                        sequence.Add("replace");
                        replaceAttempts++;
                        if (injectTransientFailure && replaceAttempts == 1)
                        {
                            // Deterministic sharing violation at the existing
                            // beforeReplace seam; no host file-lock race needed.
                            throw new IOException("simulated sharing violation",
                                unchecked((int)0x80070020));
                        }
                    });
                Assert.IsTrue(result.Published);
            }
            finally
            {
                WorkflowDocumentFile.FlushToDiskForTesting = null;
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            // beforeReplace runs once per attempt, not just on success.
            // Require exactly one fsync, one or more consecutive replace
            // attempts, and exactly one final directory sync.
            Assert.GreaterOrEqual(replaceAttempts, injectTransientFailure ? 2 : 1);
            Assert.AreEqual(replaceAttempts + 2, sequence.Count);
            Assert.AreEqual("fsync", sequence[0]);
            for (var i = 1; i <= replaceAttempts; i++)
            {
                Assert.AreEqual("replace", sequence[i]);
            }
            Assert.AreEqual("dirsync:" + _dir, sequence[sequence.Count - 1]);
            CollectionAssert.AreEqual(output.Bytes, File.ReadAllBytes(path));
        }

        [Test]
        public void PublishCreate_FsyncFailure_IoErrorLeavesNoTarget()
        {
            var path = Path.Combine(_dir, "fsync-fail.json");
            var output = WorkflowDocumentFile.BuildOutput(Document(), null);
            WorkflowDocumentFile.FlushToDiskForTesting = _ =>
                throw new IOException("simulated fsync failure");
            try
            {
                var result = WorkflowDocumentFile.PublishCreate(path, output);
                Assert.AreEqual(DocumentPublishStatus.IoError, result.Status);
            }
            finally
            {
                WorkflowDocumentFile.FlushToDiskForTesting = null;
            }
            Assert.IsFalse(File.Exists(path),
                "a flush failure never leaves or claims a durable write");
            Assert.IsEmpty(Directory.GetFiles(_dir, "*.tmp"),
                "the durable temp is cleaned up");
        }

        [Test]
        public void PublishCreate_DirectorySyncFailure_DurabilityUnproven()
        {
            var path = Path.Combine(_dir, "dirsync-fail.json");
            var output = WorkflowDocumentFile.BuildOutput(Document(), null);
            var attempts = 0;
            WorkflowDocumentFile.DirectorySyncProbe = _ =>
            {
                attempts++;
                throw new IOException("simulated directory sync failure");
            };
            try
            {
                var result = WorkflowDocumentFile.PublishCreate(path, output);
                Assert.AreEqual(
                    DocumentPublishStatus.DurabilityUnproven, result.Status);
                Assert.IsFalse(result.Published,
                    "an unproven entry is never reported durable");
            }
            finally
            {
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            Assert.AreEqual(1, attempts);
            CollectionAssert.AreEqual(output.Bytes, File.ReadAllBytes(path),
                "the create landed — only its durability is unproven");
        }

        [Test]
        public void PublishReplace_DirectorySyncFailure_DurabilityUnproven()
        {
            var path = Write(Document(), "dirsync-fail-replace.json");
            var disk = WorkflowDocumentFile.Read(path);
            var output = WorkflowDocumentFile.BuildOutput(
                Document(title: "V2"), null);
            WorkflowDocumentFile.DirectorySyncProbe = _ =>
                throw new IOException("simulated directory sync failure");
            try
            {
                var result = WorkflowDocumentFile.PublishReplace(
                    path, output, disk.BytesHash!);
                Assert.AreEqual(
                    DocumentPublishStatus.DurabilityUnproven, result.Status);
            }
            finally
            {
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            CollectionAssert.AreEqual(output.Bytes, File.ReadAllBytes(path),
                "the replace landed — only its durability is unproven");
        }

        [Test]
        public void PublishCreate_MissingAncestors_EachNewEntrySyncedBeforeTheFiles()
        {
            var dir = Path.Combine(_dir, "a", "b", "c");
            var path = Path.Combine(dir, "doc.json");
            var output = WorkflowDocumentFile.BuildOutput(Document(), null);
            var synced = new List<string>();
            WorkflowDocumentFile.DirectorySyncProbe = d =>
            {
                synced.Add(d);
                DurableRename.SyncDirectory(d);
            };
            try
            {
                Assert.IsTrue(
                    WorkflowDocumentFile.PublishCreate(path, output).Published);
            }
            finally
            {
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            CollectionAssert.AreEqual(
                new[]
                {
                    Path.Combine(_dir, "a", "b"),
                    Path.Combine(_dir, "a"),
                    _dir,
                    dir,
                },
                synced,
                "every materialized ancestor's entry is proven durable "
                + "inside its parent before the file's own entry is");
        }

        [Test]
        public void SaveToFile_DirectorySyncFailure_ReportsIoError()
        {
            // The SG-17 guarded save has no pending-write record: a
            // directory sync that fails after the publish landed is an
            // honest I/O failure — never a durable claim — while the
            // landed bytes stay untouched on disk.
            var path = Write(Document(), "save-dirsync.json");
            var baseline = Document();
            WorkflowDocumentFile.DirectorySyncProbe = _ =>
                throw new IOException("simulated directory sync failure");
            try
            {
                var result = WorkflowDocumentFile.SaveToFile(
                    path, baseline,
                    _ => Result<WorkflowDocument>.Success(Document(title: "V2")),
                    explicitOverwrite: false);
                Assert.AreEqual(DocumentSaveStatus.IoError, result.Status);
            }
            finally
            {
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            Assert.IsTrue(File.ReadAllText(path).Contains("V2"),
                "the replace landed — the failure is the unproven entry");
        }

        [Test]
        public void IntentPublish_DirectorySyncFailure_PersistPendingIntentStands()
        {
            // The full-chain interrupted publication (SPEC §H7 item 3):
            // the directory sync fails after the create landed →
            // PersistPending with the intent record standing — exactly
            // the state the next operation's recovery reads: the disk
            // already hashes to the record's output, so the reconcile
            // branch applies with no rewrite and no prompt (the GTK-level
            // reconcile itself is covered by the T-W5.3-06 recovery
            // tests and the new GraphToolkit dir-sync test).
            var path = Path.Combine(_dir, "pending.opweave.json");
            var coordinator = new JsonSaveCoordinator(_dir);
            var resolved = coordinator.ResolveOwnedPath(path).ResolvedPath!;
            var guid = "0123456789abcdef0123456789abcdef";
            var document = Document();
            var output = new DocumentPreparedOutput(
                document, WorkflowDocumentFile.BuildOutput(document, null));
            WorkflowDocumentFile.DirectorySyncProbe = _ =>
                throw new IOException("simulated directory sync failure");
            DocumentIntentPublishResult published;
            try
            {
                published = DocumentIntentPublisher.Publish(
                    coordinator, guid,
                    recordedPath: path, siblingPath: null,
                    resolvedPath: resolved,
                    kind: JsonSaveCoordinator.IntentKindCreate,
                    baseHash: JsonSaveCoordinator.IntentBaseAbsent,
                    output: output,
                    persist: () =>
                    {
                        Assert.Fail(
                            "persist must not run on an unproven publish");
                        return true;
                    });
            }
            finally
            {
                WorkflowDocumentFile.DirectorySyncProbe = null;
            }
            Assert.AreEqual(
                DocumentIntentPublishStatus.PersistPending, published.Status);
            var read = coordinator.ReadIntent(guid, path, null);
            Assert.AreEqual(IntentReadState.Valid, read.State,
                "the pending intent stands for the next operation");
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(File.ReadAllBytes(resolved)),
                read.Intent!.OutputHash,
                "the disk already hashes to the recorded output — "
                + "the reconcile precondition");
        }

        // ── SaveToFile with a document producer ───────────────────────

        [Test]
        public void SaveToFile_NewPathWithoutOverwrite_ExternalModification()
        {
            var path = Path.Combine(_dir, "new.json");
            var result = WorkflowDocumentFile.SaveToFile(
                path,
                Document(),
                nonOwned => Result<WorkflowDocument>.Success(nonOwned),
                explicitOverwrite: false);
            Assert.AreEqual(
                DocumentSaveStatus.ExternalModification, result.Status,
                "a never-synced path needs an explicit overwrite");
        }

        [Test]
        public void SaveToFile_ExplicitOverwriteProducerReceivesBaseline()
        {
            var path = Path.Combine(_dir, "first.json");
            var baseline = Document();
            WorkflowDocument? seen = null;
            var result = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwned =>
                {
                    seen = nonOwned;
                    return Result<WorkflowDocument>.Success(nonOwned);
                },
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.Saved, result.Status);
            Assert.IsTrue(File.Exists(path));
            Assert.AreSame(baseline, seen,
                "with no file on disk the merge source is the baseline");
        }

        [Test]
        public void SaveToFile_InvalidDiskJson_TerminalRefusal()
        {
            var path = Path.Combine(_dir, "corrupt.json");
            File.WriteAllText(path, "{ broken");
            var result = WorkflowDocumentFile.SaveToFile(
                path,
                Document(),
                nonOwned => Result<WorkflowDocument>.Success(nonOwned),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.InvalidJson, result.Status);
        }

        [Test]
        public void SaveToFile_InSyncDiskDocument_MergesOverDiskDocument()
        {
            var baseline = Document();
            // The on-disk document is the baseline's content with a
            // non-owned member an external edit changed: the
            // CanonicalWorkflow hash does not cover title, so the file
            // stays in-projection — but its document is distinguishable
            // from the baseline instance.
            var path = Write(Document(title: "Disk"), "linked.json");
            WorkflowDocument? seen = null;
            var result = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                nonOwned =>
                {
                    seen = nonOwned;
                    return Result<WorkflowDocument>.Success(nonOwned);
                },
                explicitOverwrite: false);
            Assert.AreEqual(DocumentSaveStatus.Saved, result.Status);
            Assert.AreNotSame(baseline, seen);
            Assert.AreEqual("Disk", seen!.Title,
                "an in-projection file's own document is the merge source");
        }

        [Test]
        public void SaveToFile_FailedProducerRefuses_DiagnosticsRefuseWithoutOverwrite()
        {
            var path = Path.Combine(_dir, "diag.json");
            var baseline = Document();
            var failed = WorkflowDocumentFile.SaveToFile(
                path,
                baseline,
                _ => Result<WorkflowDocument>.Failure(
                    ErrorCodes.Create(ErrorCodes.OW_UNITY_002, "no merge")),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.InvalidDocument, failed.Status);
            Assert.IsFalse(File.Exists(path));

            // A successful merge carrying diagnostics is refused without
            // the explicit overwrite — the SG-17 UnemittableDocument
            // consent — and the synced file is left untouched.
            var path2 = Write(baseline, "diag2.json");
            var before = File.ReadAllBytes(path2);
            var refused = WorkflowDocumentFile.SaveToFile(
                path2,
                baseline,
                _ => Result<WorkflowDocument>.Success(
                    baseline,
                    ErrorCodes.Create(ErrorCodes.OW_UNITY_002, "dropped carry")),
                explicitOverwrite: false);
            Assert.AreEqual(DocumentSaveStatus.InvalidDocument, refused.Status);
            Assert.AreEqual(before, File.ReadAllBytes(path2));

            // The same merge writes under the explicit human overwrite —
            // the consent drops the affected items by choice.
            var path3 = Write(baseline, "diag3.json");
            var consented = WorkflowDocumentFile.SaveToFile(
                path3,
                baseline,
                _ => Result<WorkflowDocument>.Success(
                    baseline,
                    ErrorCodes.Create(ErrorCodes.OW_UNITY_002, "dropped carry")),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.Saved, consented.Status);
        }

        // ── Transient retry classification ────────────────────────────

        [Test]
        public void IsTransientReplaceFailure_ClassifiesWin32Codes()
        {
            Assert.IsTrue(WorkflowDocumentFile.IsTransientReplaceFailure(
                new IOException("sharing violation", unchecked((int)0x80070020))));
            // File.Replace reports a held target as an
            // UnauthorizedAccessException whose HResult is the Win32
            // access-denied code — the .NET default for the type.
            Assert.IsTrue(WorkflowDocumentFile.IsTransientReplaceFailure(
                new UnauthorizedAccessException("denied")));
            Assert.IsFalse(WorkflowDocumentFile.IsTransientReplaceFailure(
                new SimulatedOtherFailure()));
            Assert.IsFalse(WorkflowDocumentFile.IsTransientReplaceFailure(
                new IOException("plain io error")));
        }

        // An UnauthorizedAccessException whose HResult is not the Win32
        // access-denied code — the HResult setter is protected, so only a
        // derived type can carry a different code.
        private sealed class SimulatedOtherFailure : UnauthorizedAccessException
        {
            internal SimulatedOtherFailure()
            {
                HResult = unchecked((int)0x80004005);
            }
        }
    }
}
