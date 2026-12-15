#nullable enable

// T-W5.1-06 [Edit] tests (SPEC §H9 仕様 10, §E8): the window-owned
// execution display's one-run filtering, per-node StepState channel,
// unknown-node fallback, terminal detach with final state retention,
// deliberate replacement by a new Run, and independence from validation
// badges across a projection rebuild. These fixtures use the display and
// projection directly, so they need no graphics device.

using System;
using System.Collections.Generic;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.Core.Runtime;

namespace OpWeave.LegacyEditor.Tests
{
    internal sealed class LegacyExecutionDisplayTests
    {
        [Test]
        public void StepEvents_FilterByRun_UnknownFallsBack_TerminalDetachesButRetainsFinalState()
        {
            var display = new LegacyExecutionDisplay(
                nodeId => nodeId == "work");
            var events = new StubRunEvents();
            const string runId = "run_01JLEGACYDISPLAY00000000";
            display.Attach(events, runId);

            events.PublishStep(new StepStateChanged(
                runId, 1, "work", StepState.Running, 1));
            Assert.AreEqual(StepState.Running, display.StepStates["work"]);
            Assert.IsEmpty(display.UnknownNodeEvents);

            events.PublishStep(new StepStateChanged(
                runId, 2, "missing", StepState.Failed, 1));
            Assert.AreEqual(StepState.Failed, display.StepStates["missing"]);
            Assert.AreEqual(1, display.UnknownNodeEvents.Count);
            StringAssert.Contains("missing", display.UnknownNodeEvents[0]);
            StringAssert.Contains("Failed", display.UnknownNodeEvents[0]);

            events.PublishStep(new StepStateChanged(
                "run_01JOTHER000000000000000", 3, "work", StepState.Failed, 1));
            Assert.AreEqual(StepState.Running, display.StepStates["work"],
                "events for another Run must be filtered out");

            events.PublishRun(new RunStateChanged(runId, RunState.Succeeded));
            Assert.IsFalse(display.IsAttached);
            Assert.IsNull(display.RunId);
            Assert.AreEqual(StepState.Running, display.StepStates["work"],
                "the final node-state map remains visible after detach");

            events.PublishStep(new StepStateChanged(
                runId, 4, "work", StepState.Failed, 2));
            Assert.AreEqual(StepState.Running, display.StepStates["work"],
                "an unsubscribed display must not consume later events");
        }

        [Test]
        public void NewRun_ReplacesPriorTrackedState_AndDetachIsIdempotent()
        {
            var display = new LegacyExecutionDisplay(_ => true);
            var firstEvents = new StubRunEvents();
            var secondEvents = new StubRunEvents();
            display.Attach(firstEvents, "run_first");
            firstEvents.PublishStep(new StepStateChanged(
                "run_first", 1, "old", StepState.Succeeded, 1));
            Assert.IsTrue(display.StepStates.ContainsKey("old"));

            display.Attach(secondEvents, "run_second");
            Assert.AreEqual("run_second", display.RunId);
            Assert.IsEmpty(display.StepStates,
                "a new Run deliberately clears the previous Run's display state");
            Assert.IsEmpty(display.UnknownNodeEvents);

            firstEvents.PublishStep(new StepStateChanged(
                "run_first", 2, "old", StepState.Failed, 2));
            Assert.IsEmpty(display.StepStates,
                "the prior Run's channel must have been unsubscribed");

            secondEvents.PublishStep(new StepStateChanged(
                "run_second", 1, "new", StepState.Running, 1));
            Assert.AreEqual(StepState.Running, display.StepStates["new"]);
            display.Detach();
            display.Detach();
            Assert.IsFalse(display.IsAttached);
        }

        [Test]
        public void Projection_StepStatesSurviveRebuild_AndNeverClearValidationBadges()
        {
            var document = WorkflowDocument.Create(new WorkflowDocumentData
            {
                SchemaVersion = "1.0",
                Id = "workflow.display",
                Nodes = new List<NodeData>
                {
                    new NodeData { Id = "start", Operation = "core.start", Version = 1 },
                    new NodeData { Id = "work", Operation = "test.work", Version = 1 },
                },
                ControlEdges = new List<ControlEdge> { new ControlEdge("start", "work") },
            }).Value!;
            var view = new LegacyGraphView();
            view.Rebuild(document, null);
            var diagnostic = new Diagnostic(
                "OW-VAL-001", Severity.Error, "fixture", NodeId: "work");
            view.SetDiagnostics(new Dictionary<string, IReadOnlyList<Diagnostic>>
            {
                ["work"] = new[] { diagnostic },
            });
            view.SetStepStates(new Dictionary<string, StepState>
            {
                ["work"] = StepState.Running,
            });

            Assert.AreEqual("step: Running", view.StepStateTextFor("work"));
            Assert.IsNotNull(view.BadgeFor("work"),
                "execution state must not clear the validation badge");

            view.Rebuild(document, null);
            Assert.AreEqual(StepState.Running, view.StepStateFor("work"),
                "the execution-state channel is reapplied after a projection rebuild");
            Assert.AreEqual("step: Running", view.StepStateTextFor("work"));
            Assert.IsNotNull(view.BadgeFor("work"),
                "the validation badge channel is independently reapplied too");

            view.SetStepStates(new Dictionary<string, StepState>());
            Assert.IsNull(view.StepStateTextFor("work"));
            Assert.IsNotNull(view.BadgeFor("work"),
                "clearing execution state must never clear validation diagnostics");
        }

        private sealed class StubRunEvents : IRunEvents
        {
            public event Action<RunStateChanged>? RunStateChanged;
            public event Action<StepStateChanged>? StepStateChanged;
#pragma warning disable CS0067 // interface members the display never consumes
            public event Action<RunLogEntry>? LogAppended;
            public event Action<IReadOnlyList<RegistryChange>>? RegistryChanged;
#pragma warning restore CS0067

            internal void PublishStep(StepStateChanged change) =>
                StepStateChanged?.Invoke(change);

            internal void PublishRun(RunStateChanged change) =>
                RunStateChanged?.Invoke(change);
        }
    }
}
