#nullable enable

// T-W5.3-22 [Edit] tests (SPEC §H7 item 3, §0.6 SG-17): the explicit
// arbitrary-path copy engine — the validate-before-apply import read and
// the evaluate → confirm → revision-bound-publish export loop over the
// §H7 item 3 primitives: create-only publish, expected-revision replace,
// ordered durable publication and the byte-fingerprint consent binding.
// This assembly references no GTK type and carries no
// UNITY_6000_5_OR_NEWER constraint: it compiles on every supported
// Editor.
using System;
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
    internal sealed class WorkflowDocumentTransferTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocumentServicesTransferTests"));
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
            string id = "workflow.test", string title = "Test") =>
            WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = id,
                Title = title,
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            }).Value!;

        // The output a graph-side producer supplies once — the copy's
        // bytes never depend on the target's content.
        private static DocumentPreparedOutput Output(WorkflowDocument document) =>
            DocumentSyncEvaluation.BuildPrepared(
                Result<WorkflowDocument>.Success(document), null).Value!;

        private string Write(WorkflowDocument document, string name)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllBytes(
                path, WorkflowDocumentFile.BuildOutput(document, null).Bytes);
            return path;
        }

        private static void AssertNoPartialArtifact(string directory)
        {
            Assert.AreEqual(
                0, Directory.GetFiles(directory, "*.tmp").Length,
                "no publish temp may survive");
        }

        // ── Import: read + validate, never a mutation ───────────────────

        [Test]
        public void Import_MissingFile_RefusedLeavesNothing()
        {
            var path = Path.Combine(_dir, "absent.opweave.json");
            var result = WorkflowDocumentTransfer.ReadForImport(path);
            Assert.AreEqual(
                DocumentTransferOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.Missing, result.Check!.State);
            Assert.IsFalse(File.Exists(path), "an import never writes");
        }

        [Test]
        public void Import_InvalidJson_RefusedWithDiagnosticsFileIntact()
        {
            var path = Path.Combine(_dir, "bad.opweave.json");
            File.WriteAllText(path, "{ not a workflow document");
            var result = WorkflowDocumentTransfer.ReadForImport(path);
            Assert.AreEqual(
                DocumentTransferOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.InvalidJson, result.Check!.State);
            Assert.IsTrue(
                result.Check.Diagnostics.Count != 0,
                "a refused import carries the §A3 diagnostics");
            Assert.AreEqual(
                "{ not a workflow document", File.ReadAllText(path),
                "an import never rewrites the source");
        }

        [Test]
        public void Import_ValidDocument_ImportsDocumentAndRevision()
        {
            var path = Write(Document("wf.imported", "Imported"), "ok.opweave.json");
            var raw = File.ReadAllBytes(path);
            var result = WorkflowDocumentTransfer.ReadForImport(path);
            Assert.AreEqual(
                DocumentTransferOutcome.Imported, result.Outcome);
            Assert.IsNotNull(result.Document);
            Assert.AreEqual("wf.imported", result.Document!.Id);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(raw), result.Revision,
                "the result carries the byte revision the file was read as");
            Assert.IsNull(result.Check);
            Assert.AreEqual(raw, File.ReadAllBytes(path),
                "an import never rewrites the source");
        }

        // ── Export: absent target, create-only publish ──────────────────

        [Test]
        public void Export_AbsentTarget_CreateOnlyPublishNoConfirm()
        {
            var path = Path.Combine(_dir, "new.opweave.json");
            var output = Output(Document("wf.export", "Export"));
            var result = WorkflowDocumentTransfer.Export(
                path, output,
                _ =>
                {
                    Assert.Fail("an absent target never asks for overwrite consent");
                    return DocumentSyncChoice.Cancel;
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Exported, result.Outcome);
            Assert.IsFalse(result.ConfirmationShown);
            Assert.AreEqual(
                output.Output.Bytes, File.ReadAllBytes(path));
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_IdenticalTarget_ReconcilesWithoutWriteOrPrompt()
        {
            var output = Output(Document("wf.same", "Same"));
            var path = Path.Combine(_dir, "same.opweave.json");
            File.WriteAllBytes(path, output.Output.Bytes);
            var wrote = new FileInfo(path).LastWriteTimeUtc;
            var result = WorkflowDocumentTransfer.Export(
                path, output,
                _ =>
                {
                    Assert.Fail("a byte-identical target needs no consent");
                    return DocumentSyncChoice.Cancel;
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Exported, result.Outcome);
            Assert.IsFalse(result.ConfirmationShown,
                "a re-run adds no dialog");
            Assert.AreEqual(
                wrote, new FileInfo(path).LastWriteTimeUtc,
                "a re-run adds no write or mtime change");
        }

        // ── Export: existing target, revision-bound consent ─────────────

        [Test]
        public void Export_ExistingTarget_ConfirmOverwriteBoundToPresentedRevision()
        {
            var racerBytes = WorkflowDocumentFile.BuildOutput(
                Document("wf.other", "Other"), null).Bytes;
            var path = Path.Combine(_dir, "existing.opweave.json");
            File.WriteAllBytes(path, racerBytes);
            var output = Output(Document("wf.export", "Export"));
            string? presented = null;
            var result = WorkflowDocumentTransfer.Export(
                path, output,
                check =>
                {
                    presented = check.PresentedRevision;
                    Assert.AreEqual(
                        DocumentSyncState.ExternalModification, check.State);
                    return DocumentSyncChoice.OverwriteJson;
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Exported, result.Outcome);
            Assert.IsTrue(result.ConfirmationShown);
            Assert.AreEqual(
                JsonSaveCoordinator.Sha256Hex(racerBytes), presented,
                "the confirmation presented the exact byte revision of " +
                "the file it was asked about");
            Assert.AreEqual(
                output.Output.Bytes, File.ReadAllBytes(path));
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_ExistingTarget_Decline_CancelsWithoutWrite()
        {
            var racerBytes = WorkflowDocumentFile.BuildOutput(
                Document("wf.keep", "Keep"), null).Bytes;
            var path = Path.Combine(_dir, "decline.opweave.json");
            File.WriteAllBytes(path, racerBytes);
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")),
                _ => DocumentSyncChoice.Cancel);
            Assert.AreEqual(
                DocumentTransferOutcome.Cancelled, result.Outcome);
            Assert.IsTrue(result.ConfirmationShown);
            Assert.AreEqual(racerBytes, File.ReadAllBytes(path),
                "a declined overwrite never touches the file");
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_ExistingTarget_NoConsentChannel_Refused()
        {
            var racerBytes = WorkflowDocumentFile.BuildOutput(
                Document("wf.keep", "Keep"), null).Bytes;
            var path = Path.Combine(_dir, "unattended.opweave.json");
            File.WriteAllBytes(path, racerBytes);
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")), null);
            Assert.AreEqual(
                DocumentTransferOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.ExternalModification, result.Check!.State);
            Assert.AreEqual(racerBytes, File.ReadAllBytes(path),
                "an unattended export never overwrites an existing target");
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_InvalidTarget_NeverOverwrittenEvenWithConsent()
        {
            var path = Path.Combine(_dir, "invalid.opweave.json");
            File.WriteAllText(path, "{ not a workflow document");
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")),
                _ =>
                {
                    Assert.Fail("an unparseable target never reaches the confirm");
                    return DocumentSyncChoice.OverwriteJson;
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Refused, result.Outcome);
            Assert.AreEqual(
                DocumentSyncState.InvalidJson, result.Check!.State);
            Assert.IsTrue(result.Check.Diagnostics.Count != 0);
            Assert.AreEqual(
                "{ not a workflow document", File.ReadAllText(path),
                "invalid JSON is never overwritten (SPEC §0.6 SG-17)");
            AssertNoPartialArtifact(_dir);
        }

        // ── Export: file races never silently overwritten ───────────────

        [Test]
        public void Export_ConfirmThenRace_WithdrawsConsentAndRePresentsNewRevision()
        {
            var path = Path.Combine(_dir, "raced.opweave.json");
            File.WriteAllBytes(
                path,
                WorkflowDocumentFile.BuildOutput(
                    Document("wf.original", "Original"), null).Bytes);
            var racerBytes = WorkflowDocumentFile.BuildOutput(
                Document("wf.racer", "Racer"), null).Bytes;
            var presented = new List<string?>();
            var planted = false;
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")),
                check =>
                {
                    presented.Add(check.PresentedRevision);
                    // Answer Overwrite once; the probe then plants the
                    // race before the bound publish re-verifies.
                    return presented.Count == 1
                        ? DocumentSyncChoice.OverwriteJson
                        : DocumentSyncChoice.Cancel;
                },
                publishProbe: _ =>
                {
                    if (!planted)
                    {
                        planted = true;
                        File.WriteAllBytes(path, racerBytes);
                    }
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Cancelled, result.Outcome,
                "the stale consent was withdrawn and the new revision " +
                "re-presented; the decline cancels");
            Assert.AreEqual(2, presented.Count,
                "the raced file was presented again under its new revision");
            Assert.AreNotEqual(presented[0], presented[1],
                "the second presentation carries the racer's revision");
            Assert.AreEqual(racerBytes, File.ReadAllBytes(path),
                "a raced target is never silently overwritten");
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_PlantedBetweenAbsenceAndPublish_NeverOverwrites()
        {
            var path = Path.Combine(_dir, "planted.opweave.json");
            var racerBytes = WorkflowDocumentFile.BuildOutput(
                Document("wf.racer", "Racer"), null).Bytes;
            var planted = false;
            var confirmations = 0;
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")),
                _ =>
                {
                    confirmations++;
                    return DocumentSyncChoice.Cancel;
                },
                publishProbe: _ =>
                {
                    if (!planted && !File.Exists(path))
                    {
                        planted = true;
                        File.WriteAllBytes(path, racerBytes);
                    }
                });
            Assert.AreEqual(
                DocumentTransferOutcome.Cancelled, result.Outcome);
            Assert.AreEqual(1, confirmations,
                "the planted file surfaced as an existing-target " +
                "confirmation — never silently overwritten by the create");
            Assert.AreEqual(racerBytes, File.ReadAllBytes(path));
            AssertNoPartialArtifact(_dir);
        }

        // ── Export: failure leaves no partial artifact ──────────────────

        [Test]
        public void Export_WriteFailure_ReportsIoErrorNoPartialArtifact()
        {
            var path = Path.Combine(_dir, "iofail.opweave.json");
            WorkflowDocumentFile.FlushToDiskForTesting = _ =>
                throw new IOException("forced flush failure");
            var result = WorkflowDocumentTransfer.Export(
                path, Output(Document("wf.export", "Export")), null);
            Assert.AreEqual(
                DocumentTransferOutcome.IoError, result.Outcome);
            Assert.IsFalse(File.Exists(path));
            AssertNoPartialArtifact(_dir);
        }

        [Test]
        public void Export_DurabilityUnproven_ReportedHonestly()
        {
            var path = Path.Combine(_dir, "durable.opweave.json");
            var output = Output(Document("wf.export", "Export"));
            WorkflowDocumentFile.DirectorySyncProbe = directory =>
            {
                if (File.Exists(path))
                {
                    throw new IOException("forced directory-sync failure");
                }
            };
            var result = WorkflowDocumentTransfer.Export(
                path, output, null);
            Assert.AreEqual(
                DocumentTransferOutcome.DurabilityUnproven, result.Outcome,
                "the write landed but its directory entry could not be " +
                "proven durable — reported, never claimed durable");
            Assert.AreEqual(output.Output.Bytes, File.ReadAllBytes(path));
        }
    }
}
