#nullable enable

// T-W5.3-17 [Edit] tests (SPEC §H7.3, §0.6 SG-17): the moved
// revision/conflict evaluation of OpWeave.DocumentServices — the
// Classify relation between a stored baseline hash and the on-disk file,
// the EvaluateForSave merge/conflict/refused verdict, the (P, R, output,
// B) decision key and the build step a surface's producer feeds.
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.DocumentServices;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class DocumentSyncEvaluationTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocumentSyncEvalTests"));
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
            string title = "Test") =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.test",
                Title = title,
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            }).Value!;

        private string Write(WorkflowDocument document, string name)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllBytes(
                path, WorkflowDocumentFile.BuildOutput(document, null).Bytes);
            return path;
        }

        // ── Classify ──────────────────────────────────────────────────

        [Test]
        public void Classify_MissingFile_ReportsMissingWithAbsentRevision()
        {
            var check = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(Path.Combine(_dir, "none.json")),
                "deadbeef");
            Assert.AreEqual(DocumentSyncState.Missing, check.State);
            Assert.AreEqual(
                JsonSaveCoordinator.IntentBaseAbsent, check.PresentedRevision);
        }

        [Test]
        public void Classify_InvalidJson_ReportsInvalidWithBytesRevision()
        {
            var path = Path.Combine(_dir, "bad.json");
            File.WriteAllText(path, "{ nope");
            var check = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path), "deadbeef");
            Assert.AreEqual(DocumentSyncState.InvalidJson, check.State);
            Assert.IsNotNull(check.PresentedRevision);
            Assert.AreNotEqual(
                JsonSaveCoordinator.IntentBaseAbsent, check.PresentedRevision);
        }

        [Test]
        public void Classify_MatchingProjection_InSync_Diverged_ExternalModification()
        {
            var document = Document();
            var path = Write(document, "sync.json");
            var hash = WorkflowDocumentFile.GuiOwnedHash(document);

            var inSync = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path), hash);
            Assert.AreEqual(DocumentSyncState.InSync, inSync.State);
            Assert.AreSame(
                inSync.PresentedRevision, inSync.PresentedRevision);
            Assert.AreEqual(
                WorkflowDocumentFile.Read(path).BytesHash,
                inSync.PresentedRevision);

            var diverged = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path), "0000");
            Assert.AreEqual(
                DocumentSyncState.ExternalModification, diverged.State);
            Assert.IsNotNull(diverged.Document,
                "the conflicting document the refusal names is carried");
        }

        [Test]
        public void Classify_NullBaselineHash_NeverInSync()
        {
            var path = Write(Document(), "nb.json");
            var check = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path), null);
            Assert.AreEqual(
                DocumentSyncState.ExternalModification, check.State);
        }

        // ── EvaluateForSave ───────────────────────────────────────────

        [Test]
        public void EvaluateForSave_InProjectionFile_Merges()
        {
            var document = Document();
            var path = Write(document, "merge.json");
            var eval = DocumentSyncEvaluation.EvaluateForSave(
                WorkflowDocumentFile.Read(path),
                WorkflowDocumentFile.GuiOwnedHash(document),
                (nonOwned, carry) => DocumentSyncEvaluation.BuildPrepared(
                    Result<WorkflowDocument>.Success(nonOwned), carry));
            Assert.AreEqual(DocumentSaveAction.Merge, eval.Action);
            Assert.IsNotNull(eval.Output);
        }

        [Test]
        public void EvaluateForSave_MissingFile_Conflict()
        {
            var eval = DocumentSyncEvaluation.EvaluateForSave(
                WorkflowDocumentFile.Read(Path.Combine(_dir, "gone.json")),
                "deadbeef",
                (nonOwned, carry) => DocumentSyncEvaluation.BuildPrepared(
                    Result<WorkflowDocument>.Success(nonOwned), carry));
            Assert.AreEqual(DocumentSaveAction.Conflict, eval.Action);
            Assert.AreEqual(
                DocumentSyncState.Missing, eval.Check!.State);
        }

        [Test]
        public void EvaluateForSave_InvalidJson_RefusedEvenWithConsent()
        {
            var path = Path.Combine(_dir, "broken.json");
            File.WriteAllText(path, "{ broken");
            var eval = DocumentSyncEvaluation.EvaluateForSave(
                WorkflowDocumentFile.Read(path),
                "deadbeef",
                (nonOwned, carry) => DocumentSyncEvaluation.BuildPrepared(
                    Result<WorkflowDocument>.Success(nonOwned), carry));
            Assert.AreEqual(DocumentSaveAction.Refused, eval.Action);
            Assert.AreEqual(
                DocumentSyncState.InvalidJson, eval.Check!.State);
            Assert.AreEqual(
                DocumentSaveStatus.InvalidJson, eval.SaveStatus);
        }

        [Test]
        public void EvaluateForSave_UnemittableProducer_IsConflict()
        {
            var document = Document();
            var path = Write(document, "unemit.json");
            var eval = DocumentSyncEvaluation.EvaluateForSave(
                WorkflowDocumentFile.Read(path),
                WorkflowDocumentFile.GuiOwnedHash(document),
                (nonOwned, carry) => DocumentSyncEvaluation.BuildPrepared(
                    Result<WorkflowDocument>.Failure(
                        ErrorCodes.Create(
                            ErrorCodes.OW_UNITY_002, "cannot re-emit")),
                    carry));
            Assert.AreEqual(DocumentSaveAction.Conflict, eval.Action);
            Assert.AreEqual(
                DocumentSyncState.UnemittableDocument, eval.Check!.State);
        }

        // ── BuildPrepared / DecisionKey ───────────────────────────────

        [Test]
        public void BuildPrepared_FailedProducer_PropagatesDiagnostics()
        {
            var built = DocumentSyncEvaluation.BuildPrepared(
                Result<WorkflowDocument>.Failure(
                    ErrorCodes.Create(ErrorCodes.OW_UNITY_002, "bad")),
                null);
            Assert.IsFalse(built.Ok);
            Assert.IsNotEmpty(built.Diagnostics);
            Assert.IsNull(built.Value);
        }

        [Test]
        public void DecisionKey_ChangesWithEveryComponent()
        {
            var document = Document();
            var path = Write(document, "key.json");
            var check = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path),
                WorkflowDocumentFile.GuiOwnedHash(document));
            var outputKey = "out1";
            var baseline = "base1";
            var key = DocumentSyncEvaluation.DecisionKey(
                path, check, outputKey, baseline);
            Assert.AreEqual(
                DocumentSyncEvaluation.DecisionKey(
                    path, check, outputKey, baseline),
                key, "the key is deterministic");
            Assert.AreNotEqual(
                DocumentSyncEvaluation.DecisionKey(
                    path + ".x", check, outputKey, baseline), key,
                "P is bound");
            Assert.AreNotEqual(
                DocumentSyncEvaluation.DecisionKey(
                    path, check, "out2", baseline), key,
                "the output is bound");
            Assert.AreNotEqual(
                DocumentSyncEvaluation.DecisionKey(
                    path, check, outputKey, "base2"), key,
                "B is bound");
        }
    }
}
