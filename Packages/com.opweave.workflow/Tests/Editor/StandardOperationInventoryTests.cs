#nullable enable

// T-W4.5-07 [Edit] tests: local:T-W4.5-07:operation-inventory — the
// machine-checked SPEC §I standard-Operation inventory the ticket's
// reconciliation audit is built on. The per-Operation *behavioral* evidence
// (the six §F5 interruption/tamper cases) already lives in the AT-02
// contract suites and the AT-F07 20×6 matrix; this file owns the checks
// only a whole-catalog test can express: every [OpWeaveOperation] class in
// the standard assembly maps to exactly one §I row with the declared
// Idempotency, every Reconcilable row carries its own evidence Reconcile
// (inheriting OperationBase's always-Unknown stub would never complete),
// and every Reconcile fails closed on unreadable or internally
// inconsistent evidence — including a snapshot whose recorded pre-existing
// artifact is gone, which SPEC §F5's evidence rules route to Unknown.

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Operations;
using OpWeave.Core.Runtime;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEditor.SceneManagement;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// The standard-catalog inventory: the 37 §I Operations discovered by
    /// reflection, checked row by row against the SPEC-declared idempotency
    /// and the §F5 fail-closed rules a table of per-Operation tests cannot
    /// see.
    /// </summary>
    internal sealed class StandardOperationInventoryTests
    {
        // The SPEC §I standard catalog as the test's expected table:
        // operation id → (execution mode, Undo support, idempotency) as the
        // §I row declares them (every row is version 1). Twenty
        // Reconcilable rows per §F5's table; core.subworkflow is Unsafe and
        // the remaining sixteen are Idempotent. The "wait condition" column of §I.4's Waitable rows
        // is behavioral, covered by the AT-F07 matrix's suspended-step
        // cases rather than asserted here.
        private static readonly (string Id, ExecutionMode Mode, UndoSupport Undo, Idempotency Expected)[] s_catalog =
        {
            // §I.1 Core/Scene/GameObject
            ("core.start", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("core.subworkflow", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Unsafe),
            ("unity.scene.open", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.scene.create", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.scene.save", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.scene.close", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.gameobject.create", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.gameobject.find", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.gameobject.delete", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.gameobject.set_parent", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Idempotent),
            ("unity.transform.set", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Idempotent),
            ("unity.component.add", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.component.remove", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.property.get", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.property.set", ExecutionMode.Immediate, UndoSupport.Partial, Idempotency.Idempotent),
            // §I.2 Prefab
            ("unity.prefab.create_from_gameobject", ExecutionMode.Immediate, UndoSupport.Partial, Idempotency.Reconcilable),
            ("unity.prefab.instantiate", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.prefab.apply_overrides", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.prefab.revert_overrides", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Idempotent),
            ("unity.prefab.unpack", ExecutionMode.Immediate, UndoSupport.Full, Idempotency.Reconcilable),
            ("unity.prefab.create_variant", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.prefab.open_contents", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.prefab.save_contents", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            // §I.3 Asset
            ("unity.asset.import", ExecutionMode.Waitable, UndoSupport.None, Idempotency.Idempotent),
            ("unity.asset.create_folder", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.asset.create_material", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.asset.create_scriptable_object", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.asset.find", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            ("unity.asset.move", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.asset.copy", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.asset.delete", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.asset.save_all", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Idempotent),
            // §I.4 Script/Package
            ("unity.script.create_from_template", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.script.create", ExecutionMode.Immediate, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.script.compile", ExecutionMode.Waitable, UndoSupport.None, Idempotency.Idempotent),
            ("unity.package.add", ExecutionMode.Waitable, UndoSupport.None, Idempotency.Reconcilable),
            ("unity.package.remove", ExecutionMode.Waitable, UndoSupport.None, Idempotency.Reconcilable),
        };

        // The standard assembly contains exactly the §I catalog: no row may
        // be missing, none may be added, none may be declared twice, and
        // every row's Descriptor must declare the idempotency its §I row
        // carries — a Reconcilable row misdeclared Idempotent would be
        // re-executed without evidence; an Idempotent row misdeclared
        // Reconcilable would demand evidence no spec table gives it.
        [Test]
        public void Catalog_DiscoveredOperationsMatchTheSpecTable()
        {
            var discovered = Discover();

            var actual = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var entry in discovered)
            {
                Assert.That(
                    actual.ContainsKey(entry.Id), Is.False,
                    $"Operation id '{entry.Id}' is implemented by two classes: '{entry.Type.FullName}'.");
                actual[entry.Id] = entry;
                Assert.That(entry.Version, Is.EqualTo(1),
                    $"Operation '{entry.Id}' must be version 1.");
            }

            foreach (var (id, mode, undo, idempotency) in s_catalog)
            {
                Assert.That(actual.ContainsKey(id), Is.True,
                    $"The §I row '{id}' has no implementation in the standard assembly.");
                var entry = actual[id];
                Assert.That(entry.DeclaredIdempotency, Is.EqualTo(idempotency),
                    $"Operation '{id}' declares {entry.DeclaredIdempotency} but SPEC §I requires {idempotency}.");
                Assert.That(entry.Mode, Is.EqualTo(mode),
                    $"Operation '{id}' declares mode {entry.Mode} but SPEC §I requires {mode}.");
                Assert.That(entry.Undo, Is.EqualTo(undo),
                    $"Operation '{id}' declares Undo {entry.Undo} but SPEC §I requires {undo}.");
            }
            foreach (var id in actual.Keys)
            {
                Assert.That(s_catalog.Any(row => row.Id == id), Is.True,
                    $"The standard assembly implements '{id}', which no §I row declares.");
            }
            Assert.That(actual.Count, Is.EqualTo(37));
        }

        // A Reconcilable row whose Reconcile is OperationBase's inherited
        // stub can never prove a verdict — every interruption would end in
        // Unknown. The §F5 evidence row exists only when the class itself
        // declares the method.
        [Test]
        public void Catalog_EveryReconcilableRowDeclaresItsOwnReconcile()
        {
            var discovered = Discover();
            foreach (var (id, _, _, expected) in s_catalog)
            {
                if (expected != Idempotency.Reconcilable)
                {
                    continue;
                }
                var entry = discovered.Find(e => e.Id == id);
                var reconcile = entry.Type.GetMethod(nameof(IOperation.Reconcile));
                Assert.That(reconcile, Is.Not.Null,
                    $"Reconcilable Operation '{id}' has no Reconcile method.");
                Assert.That(
                    reconcile!.DeclaringType, Is.Not.EqualTo(typeof(OperationBase)),
                    $"Reconcilable Operation '{id}' inherits OperationBase's " +
                        "always-Unknown Reconcile instead of judging its §F5 evidence row.");
            }
        }

        // §F5's fail-closed rule at the catalog level: an unreadable
        // evidence row must yield Unknown from every Reconcilable Operation,
        // and no Idempotent or Unsafe Operation may ever report Completed
        // either.
        // (core.start implements IOperation directly and throws
        // NotSupportedException — the runner never reconciles an Idempotent
        // step, and a thrown misuse is fail-closed too.)
        [Test]
        public void Catalog_EmptyEvidence_NeverCompletes()
        {
            var discovered = Discover();
            foreach (var entry in discovered)
            {
                var context = Context(entry.Id);
                ReconcileResult? verdict = null;
                NotSupportedException? thrown = null;
                try
                {
                    verdict = entry.Instance.Reconcile(
                        context, JsonValue.From(new JObject()));
                }
                catch (NotSupportedException e)
                {
                    thrown = e;
                }
                if (thrown is not null)
                {
                    Assert.That(entry.DeclaredIdempotency,
                        Is.EqualTo(Idempotency.Idempotent),
                        $"Operation '{entry.Id}' threw NotSupportedException " +
                            "on Reconcile; only an Idempotent row may do that.");
                    continue;
                }
                Assert.That(verdict, Is.TypeOf<ReconcileResult.Unknown>(),
                    $"Operation '{entry.Id}' answered '{verdict?.GetType().Name}' " +
                        "to an unreadable evidence row; only Unknown is fail-closed.");
            }
        }

        // T-W4.5-07 audit finding: the §F5 evidence row's recorded pre-state
        // must gate the "nothing there" verdict. A snapshot whose recorded
        // pre-existing artifact is gone is inconsistent evidence — Unknown,
        // like unity.script.create, unity.asset.copy, unity.asset.move and
        // both prefab.create_* rows already answer — never NotApplied, which
        // would let a re-execution attribute a foreign artifact's absence to
        // this step. One case per corrected row so every Operation's verdict
        // is observed independently: a single loop stops at its first
        // failing row and can never prove the rest. These snapshots are
        // hand-built: Preflight today always records false here (an
        // occupied path refuses), so the row is exercised with the occupied
        // flag flipped.
        [TestCase("unity.scene.create")]
        [TestCase("unity.asset.create_material")]
        [TestCase("unity.asset.create_scriptable_object")]
        [TestCase("unity.script.create_from_template")]
        public void Catalog_RecordedPreExistingTarget_Vanished_FailsClosed(
            string id)
        {
            if (string.Equals(id, "unity.scene.create", StringComparison.Ordinal))
            {
                // The scene row's verdict reaches the empty-target branch
                // the guard protects only while every loaded scene is
                // re-identifiable: an untitled (unsaved) entry in the
                // recorded or the current list is Unknown for its own
                // reason before the pathExisted question is ever asked —
                // the runner's own untitled scene masked exactly that on
                // the pre-fix tree. Normalize the loaded set to a single
                // saved scene, the fixture SceneCreateReconcileTests
                // builds, then restore the untitled state in teardown.
                try
                {
                    var scene = EditorSceneManager.NewScene(
                        NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    Assert.That(
                        EditorSceneManager.SaveScene(scene, LoadedProbeScenePath),
                        Is.True,
                        "the fixture must replace the loaded set with one saved scene");
                    AssertRecordedPreStateFailsClosed(id);
                }
                finally
                {
                    EditorSceneManager.NewScene(
                        NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(LoadedProbeScenePath);
                    AssetDatabase.Refresh();
                }
                return;
            }
            AssertRecordedPreStateFailsClosed(id);
        }

        // The saved scene the unity.scene.create case loads in place of
        // the runner's untitled scene: its loaded entry is
        // re-identifiable, so the verdict reaches the empty-target
        // branch instead of stopping at the untitled-scene guard.
        private const string LoadedProbeScenePath =
            "Assets/OpWeaveInventoryLoadedProbe.unity";

        // The shared verdict check: one Operation, one well-formed
        // snapshot whose recorded pre-existing artifact is gone — the
        // answer must be Unknown naming that vanished pre-state.
        private static void AssertRecordedPreStateFailsClosed(string id)
        {
            var entry = Discover().Find(e => e.Id == id);
            Assert.That(entry, Is.Not.Null,
                $"the §I row '{id}' has no implementation in the standard assembly");
            var verdict = entry!.Instance.Reconcile(
                Context(id), JsonValue.From(SnapshotFor(id)));

            Assert.That(verdict, Is.TypeOf<ReconcileResult.Unknown>(),
                () => $"Operation '{id}' answered " +
                    $"'{verdict.GetType().Name}' when the snapshot's recorded " +
                    "pre-existing artifact is gone; a vanished recorded " +
                    "pre-state is inconsistent evidence and must be Unknown.");
            Assert.That(
                ((ReconcileResult.Unknown)verdict).Reason,
                Does.Contain("now gone"),
                $"Operation '{id}' must attribute the verdict to the " +
                    "vanished recorded pre-state, not to another cause — " +
                    "the guard this fix adds names that evidence exactly.");
        }

        // The well-formed §F5 evidence row for one corrected Operation:
        // a snapshot that records an occupied target (pathExisted) while
        // nothing occupies the path now. For the scene row the recorded
        // loaded list is captured from the fixture's normalized state.
        private static JObject SnapshotFor(string id)
        {
            switch (id)
            {
                case "unity.scene.create":
                    return new JObject
                    {
                        ["path"] = "Assets/OpWeaveInventoryNoSuch.unity",
                        ["pathExisted"] = true,
                        ["mode"] = SceneOps.ModeAdditive,
                        ["setup"] = SceneOps.SetupEmpty,
                        ["expectedRoots"] =
                            SceneOps.ExpectedRoots(SceneOps.SetupEmpty),
                        ["expectedRootsVersion"] = SceneOps.ExpectedRootsVersion,
                        ["loadedScenes"] = SceneOps.LoadedSceneList(),
                        ["editorSessionId"] = "inventory",
                    };
                case "unity.asset.create_material":
                    Assert.That(
                        UnityEngine.Shader.Find("Standard"), Is.Not.Null,
                        "the test needs a resolvable shader for the create_material row");
                    return new JObject
                    {
                        ["path"] = "Assets/OpWeaveInventoryNoSuch.mat",
                        ["pathExisted"] = true,
                        ["shader"] = "Standard",
                        ["editorSessionId"] = "inventory",
                    };
                case "unity.asset.create_scriptable_object":
                    return new JObject
                    {
                        ["path"] = "Assets/OpWeaveInventoryNoSuch.asset",
                        ["pathExisted"] = true,
                        ["type"] = "UnityEngine.ScriptableObject",
                        ["editorSessionId"] = "inventory",
                    };
                case "unity.script.create_from_template":
                    return new JObject
                    {
                        ["path"] = "Assets/OpWeaveInventoryNoSuch.cs",
                        ["pathExisted"] = true,
                        ["template"] = "mono_behaviour",
                        ["templateVersion"] = ScriptTemplates.CurrentVersion,
                        ["className"] = "OpWeaveInventoryProbe",
                        ["expectedContentHash"] =
                            ScriptTemplates.ContentHash("probe"),
                        ["editorSessionId"] = "inventory",
                    };
                default:
                    Assert.Fail(
                        $"no recorded-pre-state snapshot is defined for '{id}'");
                    return new JObject();
            }
        }

        // The standard catalog: every concrete [OpWeaveOperation] class in
        // the Operations assembly, resolved through the same eligibility
        // machinery the Registry and the contract harness use.
        private static List<Entry> Discover()
        {
            var found = new List<Entry>();
            foreach (var type in typeof(StartOperation).Assembly.GetTypes())
            {
                if (type.IsAbstract ||
                    OperationEligibility.DeclaredIdentityOf(type) is null)
                {
                    continue;
                }
                var created = OperationEligibility.Instantiate(type);
                Assert.That(created.Ok, Is.True,
                    $"Operation class '{type.FullName}' could not be constructed.");
                var descriptor = created.Value!.Descriptor;
                found.Add(new Entry(
                    descriptor.Id, descriptor.Version,
                    descriptor.ExecutionMode, descriptor.Undo,
                    descriptor.Idempotency, type, created.Value));
            }
            return found;
        }

        private static UnityStepContext Context(string operationId) =>
            new UnityStepContext(
                new Dictionary<string, InputValue>(),
                null,
                null,
                RunnerHostFixture.Types,
                new RefResolver(),
                new StepChangeRecorder(0, "inventory"),
                new StepLogSink(
                    "inventory", 0,
                    (_, _, _, _) => Result<Unit>.Success(Unit.Value)),
                operationId: operationId);

        private sealed class Entry
        {
            internal Entry(
                string id, int version, ExecutionMode mode, UndoSupport undo,
                Idempotency declaredIdempotency,
                Type type, IOperation instance)
            {
                Id = id;
                Version = version;
                Mode = mode;
                Undo = undo;
                DeclaredIdempotency = declaredIdempotency;
                Type = type;
                Instance = instance;
            }

            internal string Id { get; }
            internal int Version { get; }
            internal ExecutionMode Mode { get; }
            internal UndoSupport Undo { get; }
            internal Idempotency DeclaredIdempotency { get; }
            internal Type Type { get; }
            internal IOperation Instance { get; }
        }
    }
}
