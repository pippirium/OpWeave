#nullable enable

using System;
using OpWeave.Core;
using OpWeave.Core.Operations;
using OpWeave.UnityAdapter;

namespace OpWeave.Operations
{
    /// <summary>
    /// The <c>core.subworkflow</c> standard Operation (SPEC §D9, §I.1): the
    /// catalog entry through which a workflow references a saved child
    /// workflow. The compiler replaces the node with the child's own steps, so
    /// no Plan holds a step of this Operation and it does nothing at run time.
    /// </summary>
    /// <remarks>
    /// <see cref="Preflight"/> and <see cref="Execute"/> throw, which the
    /// caller reports as OW-RUN-006: a step that reached them would otherwise
    /// claim success for a child that never ran.
    /// </remarks>
    [OpWeaveOperation("core.subworkflow", 1)]
    public sealed class SubworkflowOperation : OperationBase
    {
        private const string ExampleChildPath = "Assets/OpWeaveExamples/CreateMarker.opweave.json";

        private const string ExampleChildJson =
            "{\"schemaVersion\":\"1.0\",\"id\":\"example.create-marker\"," +
            "\"title\":\"Create a named marker object\"," +
            "\"inputs\":[{\"id\":\"name\",\"type\":\"core.String\",\"required\":true}]," +
            "\"outputs\":[{\"id\":\"marker\"," +
            "\"from\":{\"node\":\"create\",\"port\":\"gameObject\"}}]," +
            "\"nodes\":[" +
            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
            "{\"id\":\"create\",\"operation\":\"unity.gameobject.create\",\"version\":1}]," +
            "\"controlEdges\":[{\"from\":\"start\",\"to\":\"create\"}]," +
            "\"inputBindings\":[{\"fromInput\":\"name\"," +
            "\"to\":{\"node\":\"create\",\"port\":\"name\"}}]}";

        private const string ExampleFixtureJson = "{\"files\":[{\"path\":\"" + ExampleChildPath + "\",\"text\":\"";

        private const string ExampleWorkflowJson =
            "{\"schemaVersion\":\"1.0\",\"id\":\"example.core-subworkflow\"," +
            "\"title\":\"Create a marker through a saved workflow and place it\"," +
            "\"nodes\":[" +
            "{\"id\":\"start\",\"operation\":\"core.start\",\"version\":1}," +
            "{\"id\":\"marker\",\"operation\":\"core.subworkflow\",\"version\":1," +
            "\"parameters\":{\"workflowPath\":\"" + ExampleChildPath + "\"," +
            "\"name\":\"SpawnPoint\"}}," +
            "{\"id\":\"place\",\"operation\":\"unity.transform.set\",\"version\":1," +
            "\"parameters\":{\"position\":{\"x\":0,\"y\":1,\"z\":0}}}]," +
            "\"controlEdges\":[{\"from\":\"start\",\"to\":\"marker\"}," +
            "{\"from\":\"marker\",\"to\":\"place\"}]," +
            "\"dataEdges\":[{\"from\":{\"node\":\"marker\",\"port\":\"marker\"}," +
            "\"to\":{\"node\":\"place\",\"port\":\"target\"}}]}";

        /// <inheritdoc/>
        public override OperationDescriptor Descriptor { get; } = BuildDescriptor();

        /// <inheritdoc/>
        public override PreflightResult Preflight(StepContext ctx) => throw NotARuntimeStep();

        /// <inheritdoc/>
        public override StepResult Execute(StepContext ctx) => throw NotARuntimeStep();

        private static NotSupportedException NotARuntimeStep() =>
            new NotSupportedException(
                "core.subworkflow is resolved at compile time and is never a runtime step.");

        private static OperationDescriptor BuildDescriptor() => Op
            .Define("core.subworkflow", 1)
            .Summary("Run the steps of another saved workflow as one node with that workflow's inputs and outputs.")
            .Ja(
                "サブワークフロー",
                "保存済みの別の Workflow を 1 つのノードとして実行する。入出力はその Workflow の宣言に従う。",
                "サブワークフロー", "子ワークフロー", "再利用", "呼び出し")
            .Input("workflowPath", "unity.AssetPath", required: true,
                c => c.ConstantOnly().Pattern(@"\.opweave\.json\z"))
            .Idempotency(Idempotency.Unsafe)
            .Build() with
            {
                DisplayName = "Subworkflow",
                Description =
                    "References the saved workflow at workflowPath, a path from the " +
                    "project root below Assets/ or Packages/ that ends in " +
                    ".opweave.json. The node also takes every input and publishes " +
                    "every output that workflow declares. The compiler links the " +
                    "referenced workflow's steps into the calling workflow's Plan, " +
                    "so their side effects, approvals and recovery rules apply step " +
                    "by step. A referenced workflow cannot itself contain " +
                    "core.subworkflow.",
                Category = "Core",
                Tags = new[] { "workflow" },
                Keywords = new[] { "subworkflow", "child", "workflow", "reuse", "call" },
                Examples = new[]
                {
                    new OperationExample(
                        "Create a marker through a saved workflow and place it",
                        ParseJson(ExampleWorkflowJson),
                        ParseJson(
                            ExampleFixtureJson +
                            ExampleChildJson.Replace("\"", "\\\"") + "\"}]}")),
                },
            };

        private static JsonValue ParseJson(string text)
        {
            var parsed = JsonValue.Parse(text);
            if (!parsed.Ok || parsed.Value is null)
            {
                throw new InvalidOperationException(
                    "The core.subworkflow example JSON did not parse.");
            }
            return parsed.Value;
        }
    }
}
