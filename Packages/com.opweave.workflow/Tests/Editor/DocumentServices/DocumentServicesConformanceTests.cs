#nullable enable

// T-W5.3-17 [Edit] conformance fixture (SPEC §H7 item 3, §H8 items 1-2):
// a document-native surface consumes every shared seam of
// OpWeave.DocumentServices — seed, immutable edit session, file
// primitives, revision/conflict evaluation, the intent-guarded publish
// and the validation/run-acceptance entry points — without a single GTK
// type, an Editor window or a Unity 6000.5 define. This assembly's
// reference list carries no OpWeave.GraphToolkit at all: it compiles on
// every supported Editor, which is the consumability proof the
// extraction ticket requires.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Compiler;
using OpWeave.Core.Model;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using OpWeave.UnityAdapter.Tests;
using UnityEngine;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class DocumentServicesConformanceTests
    {
        private string _dir = null!;

        [SetUp]
        public void SetUp()
        {
            _dir = Path.GetFullPath(Path.Combine(
                Application.dataPath,
                "../Temp/OpWeaveDocumentServicesConformance"));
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

        [Test]
        public void DocumentSurface_SeedEditPublishSync_WithoutAnyGtkType()
        {
            // The seed a document-native surface derives from its own
            // asset path — the GUI-owned projection of a brand-new
            // document.
            var seed = WorkflowDocumentSeed.Create(
                "Assets/Workflows/example.opweavegraph");
            Assert.IsTrue(seed.Ok);
            Assert.AreEqual("example", seed.Value!.Title);

            // The immutable session: a controlled edit adopts a new
            // document and never mutates the baseline.
            var session = WorkflowDocumentSession.Create(seed.Value!);
            var data = WorkflowDocumentSession.ToData(session.Document);
            data.Title = "Conformed";
            var edit = session.ApplyReplacement(data);
            Assert.IsTrue(edit.Applied);
            Assert.IsTrue(session.IsDirty);

            // The guarded save: the surface's producer merges the
            // session's current document over whatever non-owned source
            // the guard picks.
            var path = Path.Combine(_dir, "example.opweave.json");
            var saved = WorkflowDocumentFile.SaveToFile(
                path,
                session.Document,
                nonOwned => Result<WorkflowDocument>.Success(session.Document),
                explicitOverwrite: true);
            Assert.AreEqual(DocumentSaveStatus.Saved, saved.Status);

            // The sync classification sees the write: the file's
            // projection now equals the session's.
            var check = DocumentSyncEvaluation.Classify(
                WorkflowDocumentFile.Read(path), session.GuiOwnedHash);
            Assert.AreEqual(DocumentSyncState.InSync, check.State);

            // The intent-guarded publish: one protocol call writes the
            // record, publishes the output, runs the caller's persist and
            // clears the record.
            var coordinator = new JsonSaveCoordinator(_dir);
            var guid = "0123456789abcdef0123456789abcdef";
            var persisted = false;
            var published = DocumentIntentPublisher.Publish(
                coordinator,
                guid,
                recordedPath: path,
                siblingPath: null,
                resolvedPath: path,
                kind: JsonSaveCoordinator.IntentKindUpdate,
                baseHash: check.PresentedRevision!,
                output: new DocumentPreparedOutput(
                    session.Document,
                    session.PrepareOutput(WorkflowDocumentFile.Read(path).Text)),
                persist: () =>
                {
                    persisted = true;
                    session.MarkSynced(check.PresentedRevision);
                    return true;
                });
            Assert.IsTrue(persisted);
            Assert.AreEqual(
                DocumentIntentPublishStatus.Published, published.Status);
            Assert.IsFalse(session.IsDirty);
            Assert.AreEqual(
                IntentReadState.Absent,
                coordinator.ReadIntent(guid, path, null).State,
                "a fully durable publish clears the intent record");
        }

        [Test]
        public void DocumentValidation_NullEnvironment_ReportsUnavailable()
        {
            // The seam is consumable GTK-free: with no runner host the
            // compile reports the environment as unavailable rather than
            // reaching into any presentation state.
            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.conformance",
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            }).Value!;
            var outcome = DocumentValidation.Compile(
                () => Result<WorkflowDocument>.Success(document),
                () => null,
                () => null,
                ValidationMode.Static,
                ActorKind.Human);
            Assert.IsTrue(outcome.EnvironmentUnavailable);
            Assert.IsNull(outcome.Report);
        }

        [Test]
        public void CompileThenAccept_RunThroughSharedSeams()
        {
            // The runner-acceptance seam exercised end to end with the
            // existing RunnerHostFixture double: the document compiles to
            // a Plan through DocumentValidation and the Plan is accepted
            // through DocumentRunAcceptance — the same chain the GTK Run
            // action drives, with no GTK type in play.
            var events = new List<string>();
            var windows = CoordinatorRunLock.IsWindowsPlatform;
            var fixture = new RunnerHostFixture(
                Path.Combine(_dir, "host"));
            try
            {
                var start = new StartOperation();
                fixture.Operations.Add(new RegisteredOperation(
                    start.Descriptor, OperationOrigin.Standard,
                    "OpWeave.Operations",
                    null, new string('a', 64), new string('b', 64))
                {
                    Implementation = start,
                });
                fixture.Register(
                    new RunnerHostFixture.MarkerOperation(
                        "test.ds.mark", events), 'd');

                var document = WorkflowDocument.Create(new WorkflowDocumentData
                {
                    SchemaVersion = "1.0",
                    Id = "workflow.conformance",
                    Nodes = new List<NodeData>
                    {
                        new NodeData
                        {
                            Id = "start",
                            Operation = "core.start",
                            Version = 1,
                        },
                        new NodeData
                        {
                            Id = "mark",
                            Operation = "test.ds.mark",
                            Version = 1,
                        },
                    },
                    ControlEdges = new List<ControlEdge>
                    {
                        new ControlEdge("start", "mark"),
                    },
                }).Value!;

                var outcome = DocumentValidation.Compile(
                    () => Result<WorkflowDocument>.Success(document),
                    () => fixture.Host.CurrentRunPolicyEnvironment(),
                    () => fixture.Snapshot(),
                    ValidationMode.Static,
                    ActorKind.Human);
                Assert.IsNotNull(outcome.Report,
                    "the compile reached the compiler: " +
                    string.Join("; ", outcome.Diagnostics));
                Assert.IsTrue(outcome.Report!.Ok,
                    "the one-node workflow validates: " +
                    string.Join("; ", outcome.Diagnostics));
                var plan = outcome.Report.Plan;
                Assert.IsNotNull(plan);

                var accepted = DocumentRunAcceptance.Accept(
                    fixture.Host, plan!, document, preStartConfirmed: true);
                Assert.IsTrue(accepted.Ok, accepted.Message);
                Assert.IsNotNull(accepted.RunId);

                // The action surfaces show the message alone, so a refusal
                // names its reason there.
                CoordinatorRunLock.IsWindowsPlatform = false;
                var refused = DocumentRunAcceptance.Accept(
                    fixture.Host, plan!, document, preStartConfirmed: true);
                Assert.IsFalse(refused.Ok, refused.Message);
                Assert.AreEqual(
                    "Run was refused at acceptance: OW-RUN-002 " +
                        CoordinatorRunLock.NonWindowsExclusionCause,
                    refused.Message);
            }
            finally
            {
                CoordinatorRunLock.IsWindowsPlatform = windows;
                fixture.Dispose();
            }
        }

        // SPEC §D9: a document surface resolves the saved child files of the open
        // project, and what it compiles really runs.
        [Test]
        public void DocumentValidation_CompilesTheSavedChild_IntoAPlanThatRuns()
        {
            var fixture = new RunnerHostFixture(Path.Combine(_dir, "host"));
            try
            {
                fixture.Register(new StartOperation(), 'a');
                using var child = new SavedChildScenario(fixture);
                var parent = WorkflowSerializer.Read(child.Parent().ToString());

                DocumentCompileOutcome Compile(ValidationMode mode) =>
                    DocumentValidation.Compile(
                        () => parent,
                        () => fixture.Host.CurrentRunPolicyEnvironment(),
                        () => fixture.Snapshot(),
                        mode,
                        ActorKind.Human);

                foreach (var mode in new[] { ValidationMode.Static, ValidationMode.DryRun })
                {
                    var outcome = Compile(mode);
                    Assert.IsTrue(outcome.Report!.Ok, string.Join("; ", outcome.Diagnostics));
                }
                Assert.IsEmpty(child.Ran, "neither mode executes a step");

                var accepted = DocumentRunAcceptance.Accept(
                    fixture.Host, Compile(ValidationMode.Static).Report!.Plan!, parent.Value!,
                    preStartConfirmed: true);
                Assert.IsTrue(accepted.Ok, accepted.Message);
                for (var i = 0; i < 5; i++)
                {
                    fixture.Host.Tick();
                }
                Assert.AreEqual(
                    RunState.Succeeded, fixture.Host.Coordinator.StateOf(accepted.RunId!));
                Assert.That(child.Ran, Is.EqualTo(SavedChildScenario.ExpectedRun));

                child.DeleteChild();
                foreach (var mode in new[] { ValidationMode.Static, ValidationMode.DryRun })
                {
                    Assert.That(
                        Compile(mode).Report!.Errors.Select(
                            error => error.Code + " " + error.NodeId),
                        Is.EqualTo(new[] { "OW-VAL-016 sub" }));
                }
            }
            finally
            {
                fixture.Dispose();
            }
        }

        [Test]
        public void DocumentValidation_NullArguments_Throw()
        {
            Assert.Throws<System.ArgumentNullException>(() =>
                DocumentValidation.Compile(
                    null!,
                    () => null,
                    () => null,
                    ValidationMode.Static,
                    ActorKind.Human));
        }

        [Test]
        public void DocumentRunAcceptance_NullArguments_Throw()
        {
            // The acceptance seam guards its contract without a runner
            // host ever being constructed in this test domain.
            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.conformance",
                Nodes = new List<NodeData>(),
                ControlEdges = new List<ControlEdge>(),
            }).Value!;
            Assert.Throws<System.ArgumentNullException>(() =>
                DocumentRunAcceptance.Accept(null!, null!, document, true));
        }

        [Test]
        public void WorkflowDocumentSeed_DerivesStableWorkflowIds()
        {
            var seed = WorkflowDocumentSeed.Create("Assets/My Graph.opweavegraph");
            Assert.IsTrue(seed.Ok);
            Assert.AreEqual("my-graph", seed.Value!.Id,
                "the WF id grammar collapses disallowed runs to '-'");
            var fallback = WorkflowDocumentSeed.Create("Assets/!!!.opweavegraph");
            Assert.AreEqual("workflow", fallback.Value!.Id,
                "a name yielding nothing falls back to 'workflow'");
        }
    }
}
