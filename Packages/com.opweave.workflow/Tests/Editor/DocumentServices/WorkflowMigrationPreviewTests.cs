#nullable enable

// T-W5.3-25 preview-lane tests (SPEC §A7, §H7 item 3): the preview is exact,
// read-only, validated before mutation, revision-bound data, and refuses
// unknown members the WorkflowDocument model cannot preserve. These tests use
// a test-local Registry; no file is written.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Migration;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using OpWeave.UnityAdapter.Tests;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class WorkflowMigrationPreviewTests
    {
        private sealed class SchemaMigration : IWorkflowMigration
        {
            public string From => "0.9";
            public string To => "1.0";
            public JObject Migrate(JObject doc)
            {
                var copy = (JObject)doc.DeepClone();
                copy["schemaVersion"] = "1.0";
                copy["title"] = "migrated\ntitle";
                copy["x-added"] = new JObject { ["endpoint"] = "https://user:abc123@example.invalid" };
                if (copy["futureMember"] is JObject futureMember)
                {
                    futureMember["keep"] = false;
                }
                return copy;
            }
        }

        private sealed class StructurallyInvalidMigration : IWorkflowMigration
        {
            public string From => "0.9";
            public string To => "1.0";
            public JObject Migrate(JObject doc)
            {
                var copy = (JObject)doc.DeepClone();
                copy["schemaVersion"] = "1.0";
                copy["nodes"] = new JArray("not-a-node");
                return copy;
            }
        }

        private const string Source = @"{
  ""schemaVersion"": ""0.9"",
  ""id"": ""preview.fixture"",
  ""title"": ""old title"",
  ""nodes"": [],
  ""controlEdges"": []
}";

        [Test]
        public void Preview_Ready_PreservesExactOrderedChangesDiffAndDoesNotMutateSource()
        {
            var original = CanonicalJson.Parse(Source).Value!;
            var before = CanonicalJson.Serialize(original);
            var preview = Build(Source, new IWorkflowMigration[] { new SchemaMigration() });

            Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, preview.Status,
                string.Join("; ", preview.ValidationDiagnostics.Select(d => d.ToString())));
            Assert.IsTrue(preview.CanApply, preview.ApplyBlockedReason());
            Assert.IsNotEmpty(preview.ValidationDiagnostics,
                "the empty fixture workflow positively exercises validation diagnostics without blocking explicit Apply");
            var renderedDiagnostics = WorkflowMigrationPreviewText.RenderDiagnostics(preview.ValidationDiagnostics);
            StringAssert.Contains("OW-", renderedDiagnostics);
            Assert.AreNotEqual("(no diagnostics)", renderedDiagnostics);
            Assert.AreEqual(1, preview.OrderedChanges.Count);
            Assert.AreEqual(MigrationChangeKind.SchemaVersion, preview.OrderedChanges[0].Kind);
            Assert.AreEqual("0.9", preview.OrderedChanges[0].FromVersion);
            Assert.AreEqual("1.0", preview.OrderedChanges[0].ToVersion);
            Assert.IsNotNull(preview.Diff);
            Assert.IsTrue(preview.Diff!.Compared);
            Assert.IsTrue(preview.Diff.Changes.Any(c =>
                c.Path == "$.schemaVersion" && c.Kind == DocumentChangeKind.Changed));
            Assert.IsTrue(preview.Diff.Changes.Any(c =>
                c.Path == "$.title" && c.Kind == DocumentChangeKind.Changed));
            Assert.IsTrue(preview.Diff.Changes.Any(c =>
                c.Path == "$.x-added" && c.Kind == DocumentChangeKind.Added));
            Assert.AreEqual(before, CanonicalJson.Serialize(original),
                "preview must never mutate the source token tree");
            Assert.IsNotNull(preview.MigratedDocument);
            Assert.AreEqual("migrated\ntitle", preview.MigratedDocument!.Title);
            Assert.IsNotNull(preview.MigratedText);
        }

        [Test]
        public void Preview_AlreadyCurrent_IsNotApplicable()
        {
            const string current = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""preview.current"",
  ""nodes"": [],
  ""controlEdges"": []
}";
            var preview = Build(current, new IWorkflowMigration[] { new SchemaMigration() });
            Assert.AreEqual(WorkflowMigrationPreviewStatus.AlreadyCurrent, preview.Status);
            Assert.IsFalse(preview.CanApply);
            Assert.IsNotNull(preview.Diff);
            Assert.AreEqual(0, preview.Diff!.Changes.Count);
        }

        [Test]
        public void Preview_UnreadableSource_AndRootArray_FailBeforeMigration()
        {
            foreach (var text in new[] { "{", "[]" })
            {
                var preview = Build(text, new IWorkflowMigration[] { new SchemaMigration() });
                Assert.AreEqual(WorkflowMigrationPreviewStatus.UnreadableSource, preview.Status);
                Assert.IsFalse(preview.CanApply);
                Assert.IsTrue(preview.MigrationDiagnostics.Any(d => d.Code == ErrorCodes.OW_WF_001));
                Assert.IsNull(preview.Diff);
            }
        }

        [Test]
        public void Preview_MigrationFailure_CarriesDiagnosticsWithoutDiff()
        {
            var preview = Build(
                Source.Replace("\"0.9\"", "\"0.8\""),
                new IWorkflowMigration[] { new SchemaMigration() });
            Assert.AreEqual(WorkflowMigrationPreviewStatus.MigrationFailed, preview.Status);
            Assert.IsTrue(preview.MigrationDiagnostics.Any(d => d.Code == ErrorCodes.OW_WF_002));
            Assert.IsNull(preview.Diff);
            Assert.IsFalse(preview.CanApply);
        }

        [Test]
        public void Preview_StructurallyInvalidMigratedDocument_IsDiffedButRefusesApply()
        {
            var preview = Build(Source, new IWorkflowMigration[] { new StructurallyInvalidMigration() });
            Assert.AreEqual(WorkflowMigrationPreviewStatus.InvalidMigratedDocument, preview.Status);
            Assert.IsFalse(preview.CanApply);
            Assert.IsNotNull(preview.Diff,
                "the human still sees exactly what the migration produced before the refusal");
            Assert.IsNotEmpty(preview.ValidationDiagnostics,
                "the structural read diagnostics explain the refusal");
            Assert.IsNull(preview.MigratedDocument);
        }

        [Test]
        public void Preview_UnknownMembers_AreDiffedButRefuseApply()
        {
            var source = Source.Replace(
                "\"controlEdges\": []",
                "\"controlEdges\": [],\n  \"futureMember\": { \"keep\": true }");
            var preview = Build(source, new IWorkflowMigration[] { new SchemaMigration() });
            Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, preview.Status);
            Assert.IsTrue(preview.HasUnknownMembers);
            Assert.IsFalse(preview.CanApply);
            Assert.IsNotNull(preview.Diff);
            Assert.IsTrue(preview.Diff!.Changes.Any(c =>
                c.Category == DocumentChangeCategory.UnknownMember));
        }

        [Test]
        public void Preview_EnvironmentOrRegistryUnavailable_IsNotApplicable()
        {
            var migrations = new IWorkflowMigration[] { new SchemaMigration() };
            var noEnvironment = WorkflowMigrationPreviewBuilder.Build(
                Source, new string('a', 64), migrations, EmptyCatalog(),
                () => null, () => EmptySnapshot());
            Assert.AreEqual(WorkflowMigrationPreviewStatus.ValidationUnavailable, noEnvironment.Status);
            Assert.IsFalse(noEnvironment.CanApply);

            var noRegistry = WorkflowMigrationPreviewBuilder.Build(
                Source, new string('a', 64), migrations, EmptyCatalog(),
                () => Result<RunPolicyEnvironment>.Success(
                    new RunPolicyEnvironment(OpWeaveSettings.Default)),
                () => null);
            Assert.AreEqual(WorkflowMigrationPreviewStatus.ValidationUnavailable, noRegistry.Status);
            Assert.IsFalse(noRegistry.CanApply);
        }

        // SPEC §D9: the preview judges a migrated parent by the saved child of the
        // open project, like the editors and the Agent commands.
        [Test]
        public void Preview_OfAParentWorkflow_ReadsItsSavedChild()
        {
            var fixture = new RunnerHostFixture(Path.Combine(
                RunnerHostFixture.ProjectRoot, "Library", "OpWeaveMigrationPreviewTests"));
            try
            {
                fixture.Register(new StartOperation(), 'a');
                using var child = new SavedChildScenario(fixture);
                var source = child.Parent();
                source["schemaVersion"] = "0.9";

                WorkflowMigrationPreview Preview() => WorkflowMigrationPreviewBuilder.Build(
                    source.ToString(), "revision",
                    new IWorkflowMigration[] { new SchemaMigration() },
                    new OperationMigrationCatalog(fixture.Snapshot()),
                    () => Result<RunPolicyEnvironment>.Success(
                        new RunPolicyEnvironment(OpWeaveSettings.Default)),
                    () => fixture.Snapshot());

                var preview = Preview();
                Assert.AreEqual(WorkflowMigrationPreviewStatus.Ready, preview.Status);
                Assert.IsEmpty(preview.ValidationDiagnostics);

                child.DeleteChild();
                Assert.That(
                    Preview().ValidationDiagnostics.Select(d => d.Code + " " + d.NodeId),
                    Is.EqualTo(new[] { "OW-VAL-016 sub" }));
            }
            finally
            {
                fixture.Dispose();
            }
        }

        [Test]
        public void Rendering_IsCompleteRedactedAndControlEscaped()
        {
            var preview = Build(Source, new IWorkflowMigration[] { new SchemaMigration() });
            var rendered = WorkflowMigrationPreviewText.RenderDiff(preview.Diff);
            StringAssert.Contains("$.x-added", rendered);
            StringAssert.Contains("***", rendered,
                "credential-shaped extension content is masked before display");
            StringAssert.DoesNotContain("abc123", rendered);
            StringAssert.Contains("\\n", rendered,
                "the control newline in the migrated title is escaped, not interpreted");
            Assert.AreEqual(preview.Diff!.Changes.Count,
                rendered.Split('\n').Length,
                "the migration preview renderer does not cap or omit diff entries");
        }

        [Test]
        public void Rendering_DiagnosticMessage_IsCredentialMaskedAndControlEscaped()
        {
            var rendered = WorkflowMigrationPreviewText.RenderDiagnostics(new[]
            {
                new Diagnostic(
                    ErrorCodes.OW_WF_001,
                    Severity.Error,
                    "credential https://user:abc123@example.invalid\nmust not leak"),
            });
            StringAssert.Contains("***", rendered);
            StringAssert.DoesNotContain("abc123", rendered);
            StringAssert.Contains("\\n", rendered);
            StringAssert.DoesNotContain("invalid\nmust", rendered,
                "the diagnostic newline is escaped rather than creating a second row");
        }

        private static WorkflowMigrationPreview Build(
            string source, IReadOnlyList<IWorkflowMigration> migrations) =>
            WorkflowMigrationPreviewBuilder.Build(
                source, new string('a', 64), migrations, EmptyCatalog(),
                () => Result<RunPolicyEnvironment>.Success(
                    new RunPolicyEnvironment(OpWeaveSettings.Default)),
                () => EmptySnapshot());

        private static OperationMigrationCatalog EmptyCatalog() =>
            new OperationMigrationCatalog(EmptySnapshot());

        private static RegistrySnapshot EmptySnapshot() =>
            new RegistrySnapshot(
                "reg_01J00000000000000000000000",
                new string('f', 64),
                Array.Empty<RegisteredOperation>(),
                Types(),
                Array.Empty<RegistryChange>(),
                Array.Empty<TypeRegistryFailure>());

        private static ITypeRegistry Types() =>
            TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    CoreTypeProvider.ProviderId, new CoreTypeProvider(), OperationOrigin.Standard),
            }).Registry;
    }
}
