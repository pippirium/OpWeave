#if UNITY_6000_5_OR_NEWER
#nullable enable

// T-W5.3-23 probe (Graph Toolkit lane shared helpers): the PERSIST-03
// unsaved-buffer recovery design probe (SPEC §H7 item 3, §0.6 SG-17;
// coverage W5.3-R03/W5.3-R05). Measurement scaffolding only — every row
// records what the Editor/toolkit actually did, never what the contract
// should be. Test-only; the fixture graph, JSON and scratch live under
// Assets/OpWeaveUbGtkProbe and Library/OpWeaveUbGtkProbe, removed after
// runs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Persistence;
using OpWeave.Core.Registry;
using OpWeave.DocumentServices;
using OpWeave.GraphToolkit;
using OpWeave.UnityAdapter;
using Unity.GraphToolkit.Editor;
using UnityEditor;
using UnityEngine;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>One recorded GTK-lane probe row; the evidence document
    /// quotes these rows verbatim.</summary>
    internal sealed class UbVerdict
    {
        internal UbVerdict(string item, string verdict, string detail)
        {
            Item = item;
            Verdict = verdict;
            Detail = detail;
        }

        internal string Item;
        internal string Verdict;
        internal string Detail;

        public override string ToString() =>
            $"UBG {Item}: {Verdict} -- {Detail}";
    }

    /// <summary>Paths, the fixture graph and the snapshot every GTK-lane
    /// probe shares — the same shapes GraphJsonSyncRestartEntry drives,
    /// factored so both the EditMode tests and the -executeMethod entry
    /// build identical worlds.</summary>
    internal static class Ubg
    {
        internal const string AssetDir = "Assets/OpWeaveUbGtkProbe";
        internal const string AssetPath = AssetDir + "/graph.opweavegraph";
        internal const string JsonPath = AssetDir + "/graph.opweave.json";
        internal const string ForceReloadScriptPath =
            AssetDir + "/UbgForceReload.cs";

        internal static string ProjectRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        internal static string StateDir =>
            Path.Combine(ProjectRoot, "Library", "OpWeaveUbGtkProbe");
        internal static string ExecStateFile =>
            Path.Combine(StateDir, "exec-reload-state.txt");

        internal static string CheckpointFile(string jobDir) =>
            Path.Combine(jobDir, "checkpoint.json");
        internal static string VerdictFile(string jobDir) =>
            Path.Combine(jobDir, "verdict.txt");
        internal static string FatalFile(string jobDir) =>
            Path.Combine(jobDir, "fatal.txt");

        private static object? s_domainSentinel;
        internal static void ArmDomainSentinel() => s_domainSentinel = new object();
        internal static bool DomainSentinelAlive => s_domainSentinel is not null;

        // The fixture graph content: a GUI-owned parameter ("name") the
        // probe edit changes so the exported output differs from both
        // the persisted graph and the linked JSON (the restart entry's
        // fixture shape).
        internal const string FixtureV1 = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.sync.ubprobe"",
  ""title"": ""Buffer probe fixture"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""alpha"", ""operation"": ""test.conv.alpha"", ""version"": 1,
      ""parameters"": { ""name"": ""Alpha"" } }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""alpha"" }
  ],
  ""x-owner"": { ""reviewed"": true }
}";

        internal const string FixtureV2 = @"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""test.sync.ubprobe"",
  ""title"": ""Buffer probe fixture"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""alpha"", ""operation"": ""test.conv.alpha"", ""version"": 1,
      ""parameters"": { ""name"": ""Alpha2"" } }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""alpha"" }
  ],
  ""x-owner"": { ""reviewed"": true }
}";

        // ── fixture graph helpers ─────────────────────────────────────

        internal static OpWeaveGraph NewGraph(string fixture)
        {
            if (!AssetDatabase.IsValidFolder(AssetDir))
            {
                AssetDatabase.CreateFolder("Assets", "OpWeaveUbGtkProbe");
            }
            if (AssetDatabase.LoadMainAssetAtPath(AssetPath) is not null)
            {
                AssetDatabase.DeleteAsset(AssetPath);
            }
            var graph = GraphDatabase.CreateGraph<OpWeaveGraph>(AssetPath);
            Require(graph is not null, "GraphDatabase.CreateGraph must return a graph");
            Import(graph!, fixture);
            return graph!;
        }

        internal static OpWeaveGraph LoadGraph()
        {
            var graph = GraphDatabase.LoadGraph<OpWeaveGraph>(AssetPath);
            Require(graph is not null, "the graph asset must load: " + AssetPath);
            return graph!;
        }

        // The disk-only view of the persisted asset: a fresh instance
        // read directly from the file, never the live edit buffer.
        internal static OpWeaveGraph LoadPersisted()
        {
            var graph =
                GraphDatabase.LoadGraphForImporter<OpWeaveGraph>(AssetPath);
            Require(graph is not null,
                "the persisted graph asset must load: " + AssetPath);
            return graph!;
        }

        internal static void Import(OpWeaveGraph graph, string fixture)
        {
            var read = GraphJsonConverter.Import(graph, fixture);
            Require(read.Ok, "the fixture must import");
        }

        // The graph's GUI-owned projection hash over the disk document's
        // non-owned members — the identity the recovery rows compare.
        internal static string ExportHash(OpWeaveGraph graph, byte[] diskBytes)
        {
            var text = System.Text.Encoding.UTF8.GetString(diskBytes);
            var disk = WorkflowSerializer.Read(text);
            Require(disk.Ok && disk.Value is not null, "the disk JSON must parse");
            var exported = GraphJsonConverter.Export(graph, disk.Value!);
            Require(exported.Ok && exported.Value is not null,
                "the graph must project over the disk document");
            return WorkflowDocumentFile.GuiOwnedHash(exported.Value!);
        }

        internal static string AssetText() =>
            File.Exists(AssetPath) ? File.ReadAllText(AssetPath) : "";

        internal static string Sha256Hex(byte[] bytes) =>
            JsonSaveCoordinator.Sha256Hex(bytes);

        internal static void EnsureAssetFolder()
        {
            if (!AssetDatabase.IsValidFolder(AssetDir))
            {
                AssetDatabase.CreateFolder("Assets", "OpWeaveUbGtkProbe");
            }
        }

        internal static void WriteForceReloadScript()
        {
            EnsureAssetFolder();
            File.WriteAllText(ForceReloadScriptPath,
                "// UBG forced recompile marker; regenerated per run.\n" +
                "internal static class UbgForceReload { internal const string Rev = \"" +
                Guid.NewGuid().ToString("N") + "\"; }\n");
        }

        internal static void CleanupTempAssets()
        {
            if (File.Exists(AssetPath) ||
                AssetDatabase.LoadMainAssetAtPath(AssetPath) != null)
            {
                AssetDatabase.DeleteAsset(AssetPath);
            }
            if (File.Exists(JsonPath))
            {
                File.Delete(JsonPath);
                if (File.Exists(JsonPath + ".meta"))
                {
                    File.Delete(JsonPath + ".meta");
                }
            }
            if (File.Exists(ForceReloadScriptPath) ||
                AssetDatabase.LoadMainAssetAtPath(ForceReloadScriptPath) != null)
            {
                AssetDatabase.DeleteAsset(ForceReloadScriptPath);
            }
            if (AssetDatabase.IsValidFolder(AssetDir))
            {
                AssetDatabase.DeleteAsset(AssetDir);
            }
        }

        internal static string Census(string dir)
        {
            if (!Directory.Exists(dir))
            {
                return "<absent>";
            }
            var entries = new List<string>();
            foreach (var f in Directory.GetFiles(dir))
            {
                entries.Add("file=" + Path.GetFileName(f));
            }
            foreach (var d in Directory.GetDirectories(dir))
            {
                entries.Add("dir=" + Path.GetFileName(d));
            }
            return entries.Count == 0 ? "<empty>" : string.Join(",", entries);
        }

        internal static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        // ── registry snapshot (the restart entry's shape) ─────────────

        internal static void InstallSnapshot() =>
            GraphToolkitRegistry.SnapshotSource = () => s_snapshot ??= BuildSnapshot();

        private static RegistrySnapshot? s_snapshot;

        private static RegistrySnapshot BuildSnapshot()
        {
            var descriptors = new[]
            {
                Op.Define("test.conv.alpha", 1)
                    .Summary("Probe fixture alpha.")
                    .Input("target", "unity.GameObjectRef", required: true)
                    .Input("name", "core.String", required: false)
                    .Output("result", "unity.GameObjectRef")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build(),
            };
            var operations = descriptors
                .Select((d, i) => new RegisteredOperation(
                    d,
                    OperationOrigin.Custom,
                    "OpWeave.UnityAdapter.Tests",
                    null,
                    new string('a', 64),
                    new string('A', 64))
                {
                    Implementation = new NoopOperation(d),
                })
                .ToArray();
            return new RegistrySnapshot(
                "reg_01J00000000000000000000000",
                new string('f', 64),
                operations,
                Types,
                Array.Empty<RegistryChange>(),
                Array.Empty<TypeRegistryFailure>());
        }

        private sealed class NoopOperation : IOperation
        {
            internal NoopOperation(OperationDescriptor descriptor) =>
                Descriptor = descriptor;

            public OperationDescriptor Descriptor { get; }

            public IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx) =>
                Array.Empty<Diagnostic>();

            public PreflightResult Preflight(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Execute(StepContext ctx) =>
                throw new NotSupportedException();
            public StepResult Poll(StepContext ctx) =>
                throw new NotSupportedException();
            public ReconcileResult Reconcile(StepContext ctx, JsonValue snapshot) =>
                throw new NotSupportedException();
            public void Cancel(StepContext ctx)
            {
            }
        }

        private static ITypeRegistry? s_types;

        private static ITypeRegistry Types =>
            s_types ??= TypeRegistryBuilder.Build(
                    new[]
                    {
                        new TypeProviderCandidate(
                            CoreTypeProvider.ProviderId,
                            new CoreTypeProvider(),
                            OperationOrigin.Standard),
                        new TypeProviderCandidate(
                            UnityTypeProvider.ProviderId,
                            new UnityTypeProvider(),
                            OperationOrigin.Standard),
                    },
                    new UnityClassRelationProvider())
                .Registry;
    }
}
#endif
