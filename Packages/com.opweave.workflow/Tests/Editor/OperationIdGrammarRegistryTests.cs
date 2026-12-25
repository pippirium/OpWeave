#nullable enable

// T-W1.5-05 [Edit] tests: local:T-W1.5-05:operation-id-grammar — the live
// Registry enumeration check of SPEC §A4 / §C3 rule 3 over the production
// build: no registered Operation id violates the grammar, every
// grammar-valid test-support probe still registers, and the probes that
// are intentionally invalid for another reason keep the same OW-OP-003
// rejection they had on main under their renamed, grammar-valid ids.
//
// [UnityTest] for the same reason SearchServiceLiveRegistryTests is: the
// production §C3 stage-1 seam reads the live Editor compile state, and a
// synchronous [Test] can build over a stale stage 1 while a cross-fixture
// probe deletion still has a script compile in flight — or queued behind
// the lock but not yet started, where isCompiling still reads false and an
// isCompiling-only wait exits early into the same stale read.
// WaitForQuietEditor refreshes, crosses a proven pending compile or armed
// reload through the bounded DrainedScriptReload instruction and
// bounded-waits a sustained quiet window so a queued compile surfaces
// inside the wait, never behind it; it never releases the runner's
// assembly-reload lock on an idle Editor the way
// `yield return new RecompileScripts(false, false)` did — that
// unconditional unlock left the lock released, so a later fixture's reload
// fired inline instead of surfacing as pending.
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Registry;
using OpWeave.UnityAdapter;
using UnityEditor;
using UnityEngine.TestTools;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// local:T-W1.5-05:operation-id-grammar — the live-Registry check:
    /// enumerates every registered Operation and asserts the SPEC §A4
    /// Operation id grammar for each (acceptance criterion "no registered
    /// Operation id in the TestProject violates the grammar").
    /// </summary>
    internal sealed class OperationIdGrammarRegistryTests
    {
        private static RegistrySnapshot LiveSnapshot()
        {
            var build = RegistryBuildHost.Rebuild(
                RegistryTypeStage.Production(AutoExtensionExclusion.Instance),
                RegistryOperationStage.Production(),
                new RegistryPublication());
            Assert.IsFalse(build.Stale, "the live registry build must not be stale");
            Assert.IsNotNull(build.Snapshot, "the live registry must publish a snapshot");
            return build.Snapshot!;
        }

        [OneTimeSetUp]
        public void OneTimeSetUp() => EditorDrain.RequireReloadProbe();
        private static IEnumerator WaitForQuietEditor() =>
            EditorDrain.Run("OperationIdGrammarRegistryTests.WaitForQuietEditor");
        // SPEC §A4 + §C3 rule 3: registration never admits a grammar-invalid
        // id, so every id the live Registry publishes matches the grammar —
        // including the test-support probes renamed by this ticket.
        [UnityTest]
        public IEnumerator EveryRegisteredOperationIdSatisfiesTheGrammar()
        {
            // UTF resumes a reload-crossed [UnityTest] enumerator at its
            // yield with every local reset — a null waiter is that
            // resume, not a fresh start: rebuild the idempotent wait
            // and relay on instead of touching the dead reference (the
            // At01AgentStepsTests DrainEditorState idiom, T-W2.4-07).
            IEnumerator? waiter = null;
            for (;;)
            {
                waiter ??= WaitForQuietEditor();
                if (!waiter.MoveNext())
                {
                    break;
                }
                yield return waiter.Current;
            }

            var snapshot = LiveSnapshot();
            Assert.Greater(snapshot.Operations.Count, 0,
                "the live Registry must register at least the standard Operations");

            var violating = snapshot.Operations
                .Where(operation => !IdGrammar.IsValidOperationId(operation.Descriptor.Id))
                .Select(operation => operation.Descriptor.Id)
                .ToList();
            Assert.That(violating, Is.Empty,
                "every registered Operation id must satisfy the SPEC §A4 grammar: " +
                string.Join(", ", violating));
        }

        // The renamed probes of this ticket: an id that violates no other
        // rule registers under its grammar-valid spelling (acceptance
        // criterion "every test-support probe that is otherwise valid
        // registers without OW-OP-003").
        [UnityTest]
        public IEnumerator RenamedProbeIdsRegister()
        {
            // UTF resumes a reload-crossed [UnityTest] enumerator at its
            // yield with every local reset — a null waiter is that
            // resume, not a fresh start: rebuild the idempotent wait
            // and relay on instead of touching the dead reference (the
            // At01AgentStepsTests DrainEditorState idiom, T-W2.4-07).
            IEnumerator? waiter = null;
            for (;;)
            {
                waiter ??= WaitForQuietEditor();
                if (!waiter.MoveNext())
                {
                    break;
                }
                yield return waiter.Current;
            }

            var snapshot = LiveSnapshot();
            foreach (var id in new[]
            {
                "test.contract.ensure_marker",
                "test.contract.marker_asset",
                "test.at02.weakened_create",
                "test.at02.weakened_prefab_create",
                "test.at02.weakened_asset_create",
            })
            {
                Assert.IsNotNull(snapshot.Find(id, 1),
                    $"the grammar-valid probe '{id}' must register (SPEC §A4)");
            }
        }

        // A probe that is intentionally invalid for another reason is still
        // rejected with the same expected diagnostic as on main — under its
        // grammar-valid id the waitable-without-Poll and unknown-side-effect
        // dummies keep their OW-OP-003 rejections (SPEC §C3 rule 3).
        [UnityTest]
        public IEnumerator IntentionallyBrokenProbesKeepTheirOwOp003Rejection()
        {
            // UTF resumes a reload-crossed [UnityTest] enumerator at its
            // yield with every local reset — a null waiter is that
            // resume, not a fresh start: rebuild the idempotent wait
            // and relay on instead of touching the dead reference (the
            // At01AgentStepsTests DrainEditorState idiom, T-W2.4-07).
            IEnumerator? waiter = null;
            for (;;)
            {
                waiter ??= WaitForQuietEditor();
                if (!waiter.MoveNext())
                {
                    break;
                }
                yield return waiter.Current;
            }

            var snapshot = LiveSnapshot();
            foreach (var id in new[] { "test.contract.no_poll", "test.contract.bad_effect" })
            {
                Assert.IsNull(snapshot.Find(id, 1),
                    $"the intentionally broken probe '{id}' must not register");
                var kept = false;
                foreach (var failure in snapshot.Failures)
                {
                    if (failure.OperationId == id &&
                        failure.Diagnostics.Any(d => d.Code == ErrorCodes.OW_OP_003))
                    {
                        kept = true;
                        break;
                    }
                }
                Assert.IsTrue(kept,
                    $"the probe '{id}' must keep its OW-OP-003 rejection");
            }
        }
    }
}
