#nullable enable

// T-W1.3-11 [Core] tests: local:T-W1.3-11:migration-port-rename-contract —
// the SPEC §A7 item 2 public migration-metadata contract (2026-11-27 OD-05):
// an Operation carrying a migration must declare its port renames through the
// now-public IOperationMigrationPortRenames interface; an explicit empty list
// declares "no renames" while an absent declaration fails closed (OW-WF-007);
// duplicate or contradictory entries — the same Kind+From twice or a From
// naming a port the migration-source version never declared — are invalid
// declarations and are refused the same way. The final fixtures compile a
// genuinely independent assembly against the shipped OpWeave.Core binary and
// drive the full declaration path through it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Migration;
using OpWeave.Core.Operations;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// [Core] fixtures for the public port-rename declaration contract of
    /// SPEC §A7 item 2 / OD-05: explicit-empty declarations permit
    /// parameter-only migration; declared renames rewrite the surrounding
    /// workflow's edge references; missing, duplicate or contradictory
    /// declarations refuse the step with OW-WF-007; and an independently
    /// compiled assembly exercises the whole path through public contracts
    /// only (no InternalsVisibleTo grant reaches it).
    /// </summary>
    internal sealed class MigrationPortRenameTests
    {
        private readonly List<string> _fixtureRoots = new List<string>();

        // ── Fakes ────────────────────────────────────────────────────────────

        // A scripted IOperationMigration: Apply rewrites the node in place.
        private sealed class FakeOperationMigration : IOperationMigration
        {
            private readonly Action<JObject> _apply;

            public FakeOperationMigration(int fromVersion, Action<JObject> apply)
            {
                FromVersion = fromVersion;
                _apply = apply;
            }

            public int FromVersion { get; }
            public void Migrate(JObject node) => _apply(node);
        }

        // The internal registered-version lookup, backed by an explicit table
        // that can also supply each version's declared port names — the data
        // the From-existence refusal needs (SPEC §A7 item 2).
        private sealed class PortAwareCatalog : IOperationMigrationCatalog
        {
            private readonly Dictionary<string, List<RegisteredOperationVersion>> _versions =
                new Dictionary<string, List<RegisteredOperationVersion>>(StringComparer.Ordinal);

            public PortAwareCatalog Register(
                string operationId, int version, IOperationMigration? migration = null,
                IReadOnlyList<OperationPortRename>? portRenames = null,
                OperationVersionPorts? ports = null,
                bool undeclaredPortRenames = false)
            {
                if (!_versions.TryGetValue(operationId, out var list))
                {
                    list = new List<RegisteredOperationVersion>();
                    _versions.Add(operationId, list);
                }
                // Every scripted migration explicitly declares its port
                // compatibility contract. Empty means no port renames;
                // undeclaredPortRenames registers a genuinely absent
                // declaration — the missing-declaration case.
                list.Add(new RegisteredOperationVersion(
                    version, migration,
                    undeclaredPortRenames ? null
                        : migration is null ? portRenames
                        : portRenames ?? Array.Empty<OperationPortRename>(),
                    ports));
                list.Sort((a, b) => a.Version.CompareTo(b.Version));
                return this;
            }

            public IReadOnlyList<RegisteredOperationVersion>? RegisteredVersions(
                string operationId) =>
                _versions.TryGetValue(operationId, out var list) ? list : null;
        }

        // A catalog whose projection throws while reading the declaration —
        // the public PortRenames getter is external code, so the failure must
        // cross the layer as OW-WF-007, never as an exception.
        private sealed class ThrowingCatalog : IOperationMigrationCatalog
        {
            private readonly string _operationId;
            private readonly Exception _failure;

            public ThrowingCatalog(string operationId, Exception failure)
            {
                _operationId = operationId;
                _failure = failure;
            }

            public IReadOnlyList<RegisteredOperationVersion>? RegisteredVersions(
                string operationId) =>
                operationId == _operationId
                    ? throw _failure
                    : new[] { new RegisteredOperationVersion(1, null) };
        }

        private static JObject Doc(string json) => JObject.Parse(json);

        private static PortAwareCatalog StartOnlyCatalog() =>
            new PortAwareCatalog().Register("core.start", 1);

        private static string Describe(IReadOnlyList<Diagnostic> diagnostics)
        {
            var builder = new StringBuilder();
            foreach (var diagnostic in diagnostics)
            {
                builder.Append(diagnostic.Code).Append(' ').Append(diagnostic.JsonPath)
                    .Append(' ').Append(diagnostic.Message).AppendLine();
            }
            return builder.ToString();
        }

        private static void AssertSingleDiagnostic(
            Result<WorkflowMigrationResult> result, string code)
        {
            Assert.IsFalse(result.Ok, "migration unexpectedly succeeded");
            Assert.AreEqual(1, result.Diagnostics.Count,
                "expected exactly one diagnostic: " + Describe(result.Diagnostics));
            Assert.AreEqual(code, result.Diagnostics[0].Code);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var root in _fixtureRoots)
            {
                LockSmokeHarness.DeleteLockRoot(root);
            }
            _fixtureRoots.Clear();
        }

        // ── The contract is public ───────────────────────────────────────────

        [Test]
        public void MigrationMetadataTypes_ArePublic()
        {
            Assert.IsTrue(typeof(OperationPortKind).IsPublic,
                "OperationPortKind must be a public SPEC §A7 type");
            Assert.IsTrue(typeof(OperationPortRename).IsPublic,
                "OperationPortRename must be a public SPEC §A7 type");
            Assert.IsTrue(typeof(IOperationMigrationPortRenames).IsPublic,
                "IOperationMigrationPortRenames must be a public SPEC §A7 interface");
            var property = typeof(IOperationMigrationPortRenames).GetProperty("PortRenames");
            Assert.IsNotNull(property, "the interface must declare PortRenames");
            Assert.AreEqual(typeof(IReadOnlyList<OperationPortRename>), property!.PropertyType,
                "the declared contract shape is IReadOnlyList<OperationPortRename>");
        }

        // ── Explicit-empty declaration: parameter-only migration ────────────

        [Test]
        public void ExplicitEmptyDeclaration_MigratesParametersOnly()
        {
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.empty-declaration"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1,
      ""parameters"": { ""oldName"": ""x"" } }
  ],
  ""controlEdges"": [ { ""from"": ""start"", ""to"": ""n1"" } ],
  ""dataEdges"": [
    { ""from"": { ""node"": ""n1"", ""port"": ""oldOut"" },
      ""to"": { ""node"": ""start"", ""port"": ""in"" } }
  ]
}");
            var snapshot = CanonicalJson.Serialize(input);
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        new[] { "in" }, new[] { "oldOut" }, new[] { "next" }))
                .Register("test.op", 2,
                    new FakeOperationMigration(1, node =>
                    {
                        var parameters = (JObject)node["parameters"]!;
                        parameters["newName"] = parameters["oldName"]!.DeepClone();
                        parameters.Remove("oldName");
                    }),
                    // The explicit-empty declaration: this step renames no
                    // ports, so surrounding edge references stay untouched.
                    Array.Empty<OperationPortRename>(),
                    new OperationVersionPorts(
                        new[] { "in" }, new[] { "newOut" }, new[] { "next" }));

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
            var document = result.Value!.Document;
            var migrated = (JObject)document["nodes"]![1]!;
            Assert.AreEqual(2, (int)migrated["version"]!);
            Assert.AreEqual("x", (string?)migrated["parameters"]!["newName"]);
            Assert.IsNull(migrated["parameters"]!["oldName"]);
            Assert.AreEqual("oldOut",
                (string?)document["dataEdges"]![0]!["from"]!["port"],
                "an explicit-empty declaration must leave edge references unchanged");
            Assert.AreEqual(snapshot, CanonicalJson.Serialize(input),
                "the caller's input document must not be mutated");
        }

        // ── Declared renames rewrite surrounding edge references ────────────

        [Test]
        public void DeclaredRenames_RewriteSurroundingEdgeReferences()
        {
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.declared-renames"",
  ""inputs"": [{ ""id"": ""wfIn"", ""type"": ""core.Json"", ""required"": false }],
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""source"", ""operation"": ""test.source"", ""version"": 1 },
    { ""id"": ""sink"", ""operation"": ""test.sink"", ""version"": 1 }
  ],
  ""controlEdges"": [
    { ""from"": ""start"", ""to"": ""source"" },
    { ""from"": ""source"", ""to"": ""sink"" }
  ],
  ""dataEdges"": [
    { ""from"": { ""node"": ""source"", ""port"": ""oldOut"" },
      ""to"": { ""node"": ""sink"", ""port"": ""in"" } },
    { ""from"": { ""node"": ""sink"", ""port"": ""out"" },
      ""to"": { ""node"": ""source"", ""port"": ""oldIn"" } }
  ],
  ""inputBindings"": [
    { ""fromInput"": ""wfIn"", ""to"": { ""node"": ""source"", ""port"": ""boundIn"" } }
  ],
  ""outputs"": [
    { ""id"": ""result"", ""from"": { ""node"": ""source"", ""port"": ""oldOut"" } }
  ]
}");
            var snapshot = CanonicalJson.Serialize(input);
            var catalog = StartOnlyCatalog()
                .Register("test.source", 1,
                    ports: new OperationVersionPorts(
                        new[] { "oldIn", "boundIn" },
                        new[] { "oldOut" },
                        new[] { "next" }))
                .Register("test.source", 2,
                    new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(
                            OperationPortKind.Output, "oldOut", "newOut"),
                        new OperationPortRename(
                            OperationPortKind.Input, "oldIn", "newIn"),
                        new OperationPortRename(
                            OperationPortKind.Control, "next", "done"),
                    },
                    new OperationVersionPorts(
                        new[] { "newIn", "boundIn" },
                        new[] { "newOut" },
                        new[] { "done" }))
                .Register("test.sink", 1,
                    ports: new OperationVersionPorts(
                        new[] { "in" }, new[] { "out" }, new[] { "next" }));

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
            var document = result.Value!.Document;
            var nodes = (JArray)document["nodes"]!;
            Assert.AreEqual(2, (int)nodes[1]!["version"]!);
            Assert.AreEqual(1, (int)nodes[2]!["version"]!,
                "the untouched node's version must not move");

            var controlEdges = (JArray)document["controlEdges"]!;
            Assert.IsNull(controlEdges[0]!["fromPort"],
                "the start edge never referenced the renamed control port");
            Assert.AreEqual("done", (string?)controlEdges[1]!["fromPort"],
                "the omitted fromPort defaults to \"next\" and is rewritten");

            var dataEdges = (JArray)document["dataEdges"]!;
            Assert.AreEqual("newOut", (string?)dataEdges[0]!["from"]!["port"]);
            Assert.AreEqual("in", (string?)dataEdges[0]!["to"]!["port"],
                "the sink's port is not a renamed input of the migrated node");
            Assert.AreEqual("out", (string?)dataEdges[1]!["from"]!["port"]);
            Assert.AreEqual("newIn", (string?)dataEdges[1]!["to"]!["port"]);

            Assert.AreEqual("boundIn",
                (string?)document["inputBindings"]![0]!["to"]!["port"],
                "an input binding to an unrenamed port stays unchanged");
            Assert.AreEqual("newOut",
                (string?)document["outputs"]![0]!["from"]!["port"]);
            Assert.AreEqual(snapshot, CanonicalJson.Serialize(input),
                "the caller's input document must not be mutated");
        }

        [Test]
        public void OperationVersionPorts_FromDescriptorProjectsEveryKind()
        {
            // The catalog-side projection T-W5.3-25 will use: a registered
            // OperationDescriptor's declared port names, split per kind.
            var descriptor = Op.Define("test.op", 1)
                .Input("inA", "core.Json", true)
                .Input("inB", "core.Json", false)
                .Output("outA", "core.Json")
                .Build();
            var ports = OperationVersionPorts.FromDescriptor(descriptor);

            Assert.IsTrue(ports.Contains(OperationPortKind.Input, "inA"));
            Assert.IsTrue(ports.Contains(OperationPortKind.Input, "inB"));
            Assert.IsTrue(ports.Contains(OperationPortKind.Output, "outA"));
            Assert.IsTrue(ports.Contains(OperationPortKind.Control, "next"),
                "the builder default control output projects too");
            Assert.IsFalse(ports.Contains(OperationPortKind.Output, "inA"),
                "a real port of the wrong kind must not match");
            Assert.IsFalse(ports.Contains(OperationPortKind.Input, "ghost"));
        }

        // ── Missing / duplicate / contradictory declarations fail closed ────

        [Test]
        public void MissingDeclaration_IsOwWf007()
        {
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.missing-declaration"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");
            var catalog = new PortAwareCatalog()
                .Register("core.start", 1)
                .Register("test.op", 1)
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    undeclaredPortRenames: true);

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
            Assert.AreEqual("$.nodes[1].version", result.Diagnostics[0].JsonPath);
        }

        [Test]
        public void DuplicateSameKindFrom_IsOwWf007()
        {
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "old" }, new[] { "next" }))
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(OperationPortKind.Output, "old", "new"),
                        new OperationPortRename(OperationPortKind.Output, "old", "other"),
                    });
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.duplicate-from"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
        }

        [Test]
        public void TwoRenamesToOneTarget_IsOwWf007()
        {
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "oldA", "oldB" }, new[] { "next" }))
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(OperationPortKind.Output, "oldA", "merged"),
                        new OperationPortRename(OperationPortKind.Output, "oldB", "merged"),
                    });
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.shared-target"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
        }

        [Test]
        public void FromUndeclaredOnSourceVersion_IsOwWf007()
        {
            // The declaration names a From port ("ghost") the migration-source
            // version never declared — a contradictory entry (SPEC §A7 item 2).
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "oldOut" }, new[] { "next" }))
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(
                            OperationPortKind.Output, "ghost", "newOut"),
                    });
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.ghost-from"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
        }

        [Test]
        public void FromDeclaredOnWrongPortKind_IsOwWf007()
        {
            // "oldIn" is a real source-version port, but of kind Input — a
            // rename declared as Output is still contradictory.
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        new[] { "oldIn" }, new[] { "oldOut" }, new[] { "next" }))
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(
                            OperationPortKind.Output, "oldIn", "newOut"),
                    });
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.wrong-kind"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
        }

        [Test]
        public void RenameWithoutSourcePortInventory_Proceeds()
        {
            // A catalog that supplies no declared-port inventory for the
            // source version (ports: null) cannot run the From-existence
            // check; the remaining declaration rules still apply and the
            // rewrite proceeds — the pre-existing catalogue contract.
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1)
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(
                            OperationPortKind.Output, "oldOut", "newOut"),
                    });
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.no-inventory"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": [],
  ""dataEdges"": [
    { ""from"": { ""node"": ""n1"", ""port"": ""oldOut"" },
      ""to"": { ""node"": ""start"", ""port"": ""in"" } }
  ]
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
            Assert.AreEqual("newOut",
                (string?)result.Value!.Document["dataEdges"]![0]!["from"]!["port"]);
        }

        [Test]
        public void ChainedSteps_CheckFromAgainstEachSourceVersion()
        {
            // Each step's From names are checked against the version that
            // step migrates from — the v1->v2 rename against v1's ports, the
            // v2->v3 rename against v2's ports.
            var catalog = StartOnlyCatalog()
                .Register("test.op", 1,
                    ports: new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "a" }, new[] { "next" }))
                .Register("test.op", 2, new FakeOperationMigration(1, _ => { }),
                    new[]
                    {
                        new OperationPortRename(OperationPortKind.Output, "a", "b"),
                    },
                    new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "b" }, new[] { "next" }))
                .Register("test.op", 3, new FakeOperationMigration(2, _ => { }),
                    new[]
                    {
                        new OperationPortRename(OperationPortKind.Output, "b", "c"),
                    },
                    new OperationVersionPorts(
                        Array.Empty<string>(), new[] { "c" }, new[] { "next" }));
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.chained-renames"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": [],
  ""dataEdges"": [
    { ""from"": { ""node"": ""n1"", ""port"": ""a"" },
      ""to"": { ""node"": ""start"", ""port"": ""in"" } }
  ]
}");

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
            var document = result.Value!.Document;
            Assert.AreEqual(3, (int)document["nodes"]![1]!["version"]!);
            Assert.AreEqual("c",
                (string?)document["dataEdges"]![0]!["from"]!["port"],
                "each step rewrote the reference with its own source ports");
            Assert.AreEqual(2, result.Value.Changes.Count);
        }

        [Test]
        public void ThrowingDeclarationRead_IsOwWf007WithoutEcho()
        {
            const string sentinel = "SECRET_SENTINEL_DO_NOT_LOG";
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.throwing-declaration"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""test.op"", ""version"": 1 }
  ],
  ""controlEdges"": []
}");
            var catalog = new ThrowingCatalog(
                "test.op", new InvalidOperationException(sentinel));

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            AssertSingleDiagnostic(result, ErrorCodes.OW_WF_007);
            Assert.That(result.Diagnostics[0].Message, Does.Not.Contain(sentinel));
        }

        // ── Independent assembly: public contracts only ─────────────────────

        // The SPEC §A7 test: an independent assembly compiles and exercises
        // the migration-declaration path using public contracts only. The
        // fixture is compiled here by the dotnet SDK against the loaded
        // OpWeave.Core binary — its assembly name carries no
        // InternalsVisibleTo grant, so a successful build is itself the proof
        // that public contracts suffice.
        [Test]
        public void IndependentFixtureAssembly_CompilesAndUsesPublicDeclarations()
        {
            var dll = BuildFixture(ExternalFixtureSource, "OpWeave.MigrationFixture");
            var assembly = Assembly.LoadFrom(dll);

            var renaming = InstantiatePublicMigration(
                assembly, "OpWeave.Fixtures.RenamingMigration");
            var empty = InstantiatePublicMigration(
                assembly, "OpWeave.Fixtures.ParameterOnlyMigration");

            // The catalog projection is the same shape the production
            // OperationMigrationCatalog builds: the implementation as
            // IOperationMigration plus its IOperationMigrationPortRenames
            // declaration.
            var input = Doc(@"{
  ""schemaVersion"": ""1.0"",
  ""id"": ""example.external-fixture"",
  ""nodes"": [
    { ""id"": ""start"", ""operation"": ""core.start"", ""version"": 1 },
    { ""id"": ""n1"", ""operation"": ""fixture.op"", ""version"": 1,
      ""parameters"": { ""oldName"": ""x"" } },
    { ""id"": ""n2"", ""operation"": ""fixture.quiet"", ""version"": 1,
      ""parameters"": { ""v"": 1 } }
  ],
  ""controlEdges"": [],
  ""dataEdges"": [
    { ""from"": { ""node"": ""n1"", ""port"": ""oldOut"" },
      ""to"": { ""node"": ""n2"", ""port"": ""oldIn"" } }
  ]
}");

            var catalog = StartOnlyCatalog()
                .Register("fixture.op", 1,
                    ports: new OperationVersionPorts(
                        new[] { "oldIn" }, new[] { "oldOut" }, new[] { "next" }))
                .Register("fixture.op", 2,
                    (IOperationMigration)renaming,
                    ((IOperationMigrationPortRenames)renaming).PortRenames,
                    new OperationVersionPorts(
                        new[] { "newIn" }, new[] { "newOut" }, new[] { "next" }))
                .Register("fixture.quiet", 1)
                .Register("fixture.quiet", 2,
                    (IOperationMigration)empty,
                    ((IOperationMigrationPortRenames)empty).PortRenames);

            var result = WorkflowMigrator.Migrate(
                input, Array.Empty<IWorkflowMigration>(), catalog);

            Assert.IsTrue(result.Ok, Describe(result.Diagnostics));
            var document = result.Value!.Document;
            var nodes = (JArray)document["nodes"]!;
            Assert.AreEqual(2, (int)nodes[1]!["version"]!);
            Assert.AreEqual("x", (string?)nodes[1]!["parameters"]!["newName"],
                "the external migration rewrote the node parameters");
            Assert.AreEqual(2, (int)nodes[2]!["version"]!);
            Assert.AreEqual(true, (bool?)nodes[2]!["parameters"]!["migrated"],
                "the explicit-empty external migration rewrote parameters");
            var edge = document["dataEdges"]![0]!;
            Assert.AreEqual("newOut", (string?)edge["from"]!["port"],
                "the external rename declaration rewrote the edge source");
            Assert.AreEqual("oldIn", (string?)edge["to"]!["port"],
                "the quiet node's port stays — its declaration was empty");
        }

        [Test]
        public void IndependentFixtureAssembly_CannotSeeInternals()
        {
            // The mirror of the positive case: a fixture that reaches for the
            // internal WorkflowMigrator must not compile — the assembly has
            // no InternalsVisibleTo grant, so internals stay unreachable.
            var build = TryBuildFixture(
                InternalAccessFixtureSource, "OpWeave.MigrationInternalsProbe");

            Assert.AreNotEqual(0, build.Build.Exit,
                "a fixture touching Core internals unexpectedly compiled:\n" +
                build.Build.Output);
            Assert.That(build.Build.Output, Does.Contain("CS0122"),
                "the failure must be an accessibility error, not another cause:\n" +
                build.Build.Output);
        }

        // ── Fixture assembly build/loading ──────────────────────────────────

        private sealed class DotnetResult
        {
            internal int Exit;
            internal string Output = string.Empty;
        }

        private sealed class FixtureBuild
        {
            internal string Root = string.Empty;
            internal DotnetResult Build = new DotnetResult();
        }

        private static IOperationMigrationPortRenames InstantiatePublicMigration(
            Assembly assembly, string typeName)
        {
            var type = assembly.GetType(typeName);
            Assert.IsNotNull(type, "fixture type missing: " + typeName);
            var instance = Activator.CreateInstance(type!);
            Assert.IsInstanceOf<IOperationMigration>(instance,
                typeName + " must implement the public IOperationMigration");
            Assert.IsInstanceOf<IOperationMigrationPortRenames>(instance,
                typeName + " must implement the public IOperationMigrationPortRenames");
            return (IOperationMigrationPortRenames)instance!;
        }

        private string BuildFixture(string source, string assemblyName)
        {
            var build = TryBuildFixture(source, assemblyName);
            Assert.AreEqual(0, build.Build.Exit,
                "the independent fixture assembly failed to compile against the " +
                "public contract surface:\n" + build.Build.Output);
            var dll = FixtureDllPath(build.Root, assemblyName);
            Assert.IsTrue(File.Exists(dll), "built fixture assembly missing: " + dll);
            return dll;
        }

        private FixtureBuild TryBuildFixture(string source, string assemblyName)
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "OpWeave.MigrationFixture." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            _fixtureRoots.Add(root);
            var project = Path.Combine(root, assemblyName + ".csproj");
            File.WriteAllText(
                project,
                FixtureProject(
                    assemblyName,
                    typeof(IOperationMigration).Assembly.Location,
                    NewtonsoftReferencePath()));
            File.WriteAllText(Path.Combine(root, "Fixture.cs"), source);
            return new FixtureBuild
            {
                Root = root,
                Build = RunDotnet(
                    "build \"" + project + "\" -c Release --nologo -v q", 180000),
            };
        }

        private static string FixtureDllPath(string root, string assemblyName) =>
            Path.Combine(root, "bin", "Release", "netstandard2.1", assemblyName + ".dll");

        // The netstandard2.1 fixture must reference a netstandard-compatible
        // Newtonsoft.Json. Under the dotnet host the loaded copy is the
        // net6.0+ build (unresolvable from netstandard2.1), so prefer the
        // NuGet-cached netstandard2.0 build of the same major version; under
        // Unity the loaded copy is already netstandard-compatible.
        private static string NewtonsoftReferencePath()
        {
            var loaded = typeof(JObject).Assembly.Location;
            var loadedMajor = typeof(JObject).Assembly.GetName().Version?.Major;
            var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrEmpty(nugetRoot))
            {
                // Environment.GetFolderPath would resolve outside the
                // run root; the profile env vars give the same default
                // NuGet cache root.
                var userProfile =
                    Environment.GetEnvironmentVariable("USERPROFILE") ??
                    Environment.GetEnvironmentVariable("HOME") ?? "";
                nugetRoot = Path.Combine(
                    userProfile, ".nuget", "packages");
            }
            var packageRoot = Path.Combine(nugetRoot, "newtonsoft.json");
            if (Directory.Exists(packageRoot))
            {
                Version? best = null;
                var bestPath = (string?)null;
                foreach (var dir in Directory.GetDirectories(packageRoot))
                {
                    var candidate = Path.Combine(
                        dir, "lib", "netstandard2.0", "Newtonsoft.Json.dll");
                    if (File.Exists(candidate) &&
                        Version.TryParse(Path.GetFileName(dir), out var version) &&
                        version.Major == loadedMajor &&
                        (best is null || version > best))
                    {
                        best = version;
                        bestPath = candidate;
                    }
                }
                if (bestPath != null)
                {
                    return bestPath;
                }
            }
            return loaded;
        }

        // The generated project references the loaded OpWeave.Core and
        // Newtonsoft.Json binaries by path — the same assemblies the tests
        // run against — with Private=false so dependencies are not copied
        // next to the fixture and type identity stays unified.
        private static string FixtureProject(
            string assemblyName, string coreDll, string newtonsoftDll) =>
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <TargetFramework>netstandard2.1</TargetFramework>\n" +
            "    <AssemblyName>" + assemblyName + "</AssemblyName>\n" +
            "    <Nullable>enable</Nullable>\n" +
            "    <LangVersion>9</LangVersion>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            "    <Reference Include=\"OpWeave.Core\">" +
            "<HintPath>" + coreDll + "</HintPath><Private>false</Private></Reference>\n" +
            "    <Reference Include=\"Newtonsoft.Json\">" +
            "<HintPath>" + newtonsoftDll + "</HintPath><Private>false</Private></Reference>\n" +
            "  </ItemGroup>\n" +
            "</Project>\n";

        private static DotnetResult RunDotnet(string arguments, int timeoutMilliseconds)
        {
            var psi = new ProcessStartInfo("dotnet", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            Process? process;
            try
            {
                process = Process.Start(psi);
            }
            catch (Exception e)
            {
                Assert.Fail("the dotnet SDK host could not be started " +
                    "(the fixture compile needs dotnet on PATH): " + e.Message);
                throw;
            }
            var stdout = process!.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMilliseconds))
            {
                try { process.Kill(); } catch (Exception) { /* best effort */ }
                Assert.Fail("dotnet " + arguments + " did not finish within " +
                    timeoutMilliseconds + " ms");
            }
            return new DotnetResult
            {
                Exit = process.ExitCode,
                Output = stdout.Result + stderr.Result,
            };
        }

        // ── Embedded independent-assembly fixture sources ───────────────────

        // Uses only the public SPEC §A7 declaration path: IOperationMigration
        // plus IOperationMigrationPortRenames over public
        // OperationPortRename/OperationPortKind.
        private const string ExternalFixtureSource = @"
#nullable enable
using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Migration;

namespace OpWeave.Fixtures
{
    public sealed class RenamingMigration : IOperationMigration, IOperationMigrationPortRenames
    {
        public int FromVersion => 1;

        public IReadOnlyList<OperationPortRename> PortRenames { get; } =
            new List<OperationPortRename>
            {
                new OperationPortRename(OperationPortKind.Output, ""oldOut"", ""newOut""),
                new OperationPortRename(OperationPortKind.Input, ""oldIn"", ""newIn""),
            }.AsReadOnly();

        public void Migrate(JObject node)
        {
            var parameters = (JObject)node[""parameters""]!;
            parameters[""newName""] = parameters[""oldName""]!.DeepClone();
            parameters.Remove(""oldName"");
        }
    }

    public sealed class ParameterOnlyMigration : IOperationMigration, IOperationMigrationPortRenames
    {
        public int FromVersion => 1;

        public IReadOnlyList<OperationPortRename> PortRenames { get; } =
            Array.Empty<OperationPortRename>();

        public void Migrate(JObject node)
        {
            var parameters = (JObject)node[""parameters""]!;
            parameters[""migrated""] = true;
        }
    }
}
";

        // Reaches for an internal Core type — must not compile in an
        // assembly without an InternalsVisibleTo grant.
        private const string InternalAccessFixtureSource = @"
#nullable enable
using OpWeave.Core.Migration;

namespace OpWeave.Fixtures
{
    public sealed class InternalAccessProbe
    {
        public static string Touch() => typeof(WorkflowMigrator).FullName!;
    }
}
";
    }
}
