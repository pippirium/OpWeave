#nullable enable

// T-W5.1-06 [Edit] tests: the exact-6000.0 legacy editor against the
// cross-version corpus. Opening a committed corpus document and invoking the
// real legacy Save command without edits must perform no write — byte content
// and last-write timestamp are unchanged — while the parsed document's §A4
// canonical form remains the source corpus's canonical form. The manifest is
// tested for completeness and, crucially in this repair session, honesty: the
// current files are a provisional hand-authored scaffold, not fabricated
// production-path GUI evidence.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core.Model;
using OpWeave.DocumentServices;
using OpWeave.LegacyEditor;
using OpWeave.UnityAdapter.Tests;
using UnityEditor;
using UnityEngine;

namespace OpWeave.LegacyEditor.Tests
{
    [TestFixture]
    internal sealed class LegacyInteropCorpusTests
    {
        private static readonly string[] Cases =
        {
            "start-only.opweave.json",
            "control-data-parameters.opweave.json",
            "workflow-io.opweave.json",
            "presence-null-empty.opweave.json",
            "layout-notes-extensions.opweave.json",
        };

        private readonly List<LegacyWorkflowWindow> _windows = new List<LegacyWorkflowWindow>();
        private string _dir = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.Combine(
                RunnerHostFixture.ProjectRoot, "Temp",
                "opweave-legacyinterop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyEditorCommands.WindowPresenter = _ => { };
            LegacyExecutionActions.ResetExecutionTestState();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var window in _windows.ToList())
            {
                if (window != null)
                {
                    UnityEngine.Object.DestroyImmediate(window);
                }
            }
            _windows.Clear();
            LegacyJsonSync.ClearSyncTestState();
            LegacyEditorCommands.ClearCommandTestState();
            LegacyExecutionActions.ResetExecutionTestState();
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        [TestCaseSource(nameof(Cases))]
        public void GtkExportedCorpus_OpenSaveWithoutEdits_WritesNothing_AndCanonicalMatches(string fileName)
        {
            var source = CorpusPath("gtk-exported", fileName);
            Assert.IsTrue(File.Exists(source), "missing corpus file: " + source);
            var target = Path.Combine(_dir, fileName);
            File.Copy(source, target);
            var beforeBytes = File.ReadAllBytes(target);
            var beforeWriteTime = File.GetLastWriteTimeUtc(target);
            var stored = LegacyEditorCommands.ToStoredPath(target);

            var window = LegacyEditorCommands.OpenForPath(stored, null);
            Assert.IsNotNull(window, "the corpus file must open through the real legacy open path");
            _windows.Add(window!);
            Assert.IsNotNull(window!.Document);

            var sourceRead = WorkflowDocumentFile.Read(source);
            Assert.IsNull(sourceRead.ErrorMessage);
            Assert.IsNotNull(sourceRead.ParsedDocument,
                "the corpus file must parse: " + source);
            Assert.AreEqual(
                sourceRead.ParsedDocument!.Canonical.CanonicalText,
                window!.Document!.Canonical.CanonicalText,
                "the opened document must keep the corpus's §A4 canonical form");

            var save = window.SaveDocument();

            Assert.IsNotNull(save, "the real legacy Save command must return a sync result");
            Assert.AreEqual(DocumentSyncOutcome.Saved, save!.Outcome,
                "an unedited corpus document must reconcile as a coherent successful save, not a refusal");
            CollectionAssert.AreEqual(beforeBytes, File.ReadAllBytes(target),
                "opening without edits and saving must write zero bytes");
            Assert.AreEqual(beforeWriteTime, File.GetLastWriteTimeUtc(target),
                "a no-edit save must not touch the file timestamp");
        }

        [Test]
        public void GtkExportedCorpus_ManifestIsComplete_Parseable_AndHonest()
        {
            AssertManifestCompleteAndParseable("gtk-exported");
        }

        [Test]
        public void LegacySavedCorpus_ManifestIsComplete_Parseable_AndHonest()
        {
            AssertManifestCompleteAndParseable("legacy-saved");
        }

        private static void AssertManifestCompleteAndParseable(string lane)
        {
            var manifest = File.ReadAllText(CorpusPath("", "manifest.md"));
            foreach (var fileName in Cases)
            {
                StringAssert.Contains(fileName, manifest,
                    "manifest omits corpus file " + fileName);
                var path = CorpusPath(lane, fileName);
                Assert.IsTrue(File.Exists(path), "missing corpus file: " + path);
                var parsed = WorkflowSerializer.Read(File.ReadAllText(path));
                Assert.IsTrue(parsed.Ok,
                    fileName + " must parse as a workflow document: " +
                    string.Join(";", parsed.Diagnostics.Select(d => d.Code)));
            }
            var lanes = new[] { "gtk-exported", "legacy-saved" };
            var rows = lanes.SelectMany(laneName => Cases.Select(fileName =>
                    ManifestRow(manifest, laneName, fileName)))
                .ToArray();
            var pendingCount = rows.Count(row =>
                row.Contains("production-path pending", StringComparison.Ordinal));
            Assert.IsTrue(pendingCount == 0 || pendingCount == Cases.Length * lanes.Length,
                "provenance must be uniformly provisional or uniformly regenerated; mixed provenance is not honest cross-version evidence");
            if (pendingCount == Cases.Length * lanes.Length)
            {
                foreach (var row in rows)
                {
                    StringAssert.Contains("hand-authored", row,
                        "a provisional row must not disguise the scaffold as GUI output");
                }
                StringAssert.Contains("do **not** satisfy", manifest,
                    "the provisional manifest must state that the scaffold is not acceptance evidence");
                return;
            }

            foreach (var laneName in lanes)
            {
                var expectedEditor = laneName == "gtk-exported"
                    ? "6000.5.11f1_5c3a1087d8e4"
                    : "6000.0.67f1_78a1c2bbeb6a";
                foreach (var fileName in Cases)
                {
                    var row = ManifestRow(manifest, laneName, fileName);
                    Assert.IsFalse(row.Contains("hand-authored", StringComparison.Ordinal),
                        laneName + "/" + fileName + " still claims hand-authored provenance");
                    Assert.IsFalse(row.Contains("provisional", StringComparison.OrdinalIgnoreCase),
                        laneName + "/" + fileName + " still claims provisional provenance");
                    StringAssert.Contains(expectedEditor, row,
                        laneName + "/" + fileName + " must bind its exact production editor row by row");
                    Assert.IsTrue(ContainsHex64(row),
                        laneName + "/" + fileName + " must bind its produced bytes with a SHA-256-sized hex digest");
                    Assert.IsTrue(
                        row.Contains("artifact", StringComparison.OrdinalIgnoreCase) ||
                        row.Contains("capture", StringComparison.OrdinalIgnoreCase),
                        laneName + "/" + fileName + " must identify capture/artifact evidence row by row");
                }
            }
        }

        private static string ManifestRow(string manifest, string lane, string fileName)
        {
            var sectionMarker = "## " + lane + "/";
            var sectionStart = manifest.IndexOf(sectionMarker, StringComparison.Ordinal);
            Assert.GreaterOrEqual(sectionStart, 0, "manifest omits section " + lane);
            var nextSection = manifest.IndexOf("\n## ", sectionStart + sectionMarker.Length,
                StringComparison.Ordinal);
            var sectionEnd = nextSection >= 0 ? nextSection : manifest.Length;
            var section = manifest.Substring(sectionStart, sectionEnd - sectionStart);
            var matchingRows = section.Split('\n')
                .Where(line => line.Contains("`" + fileName + "`", StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(1, matchingRows.Length,
                "manifest must contain exactly one row for " + lane + "/" + fileName);
            return matchingRows[0];
        }

        private static bool ContainsHex64(string text)
        {
            for (var start = 0; start + 64 <= text.Length; start++)
            {
                var allHex = true;
                for (var index = start; index < start + 64; index++)
                {
                    var c = text[index];
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    {
                        allHex = false;
                        break;
                    }
                }
                if (allHex)
                {
                    return true;
                }
            }
            return false;
        }

        private static string CorpusPath(string lane, string fileName)
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(
                typeof(LegacyWorkflowWindow).Assembly);
            Assert.IsNotNull(info, "the com.opweave.workflow package must resolve");
            var root = info!.resolvedPath;
            return string.IsNullOrEmpty(lane)
                ? Path.Combine(root, "Tests", "Editor", "LegacyInterop", "Corpus", fileName)
                : Path.Combine(root, "Tests", "Editor", "LegacyInterop", "Corpus", lane, fileName);
        }
    }
}
