#nullable enable

// T-W4.6-14 [Core] tests: the fault-injection coverage manifest is the
// matrix's contract — these checks prove the machine-readable document
// enumerates every in-scope Operation x fault-point x restart-mode cell
// with no silent omissions, that every expected verdict is legal for the
// Operation's declared idempotency policy, and that every exclusion and
// deferred row carries its reason. Registry-level consistency (the same
// ids and policies discovered from the real descriptors) is checked in
// Tests/Editor/FaultInjectionMatrix.

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using OpWeave.Core;

namespace OpWeave.Core.Tests
{
    internal sealed class FaultInjectionManifestTests
    {
        // SPEC §I: the standard Operation catalog — 32 mutation rows in
        // scope, 5 read-only, sentinel or compile-time rows excluded
        // with reasons.
        private static readonly string[] StandardOperationIds =
        {
            "core.start", "core.subworkflow",
            "unity.asset.copy", "unity.asset.create_folder",
            "unity.asset.create_material", "unity.asset.create_scriptable_object",
            "unity.asset.delete", "unity.asset.find", "unity.asset.import",
            "unity.asset.move", "unity.asset.save_all",
            "unity.component.add", "unity.component.remove",
            "unity.gameobject.create", "unity.gameobject.delete",
            "unity.gameobject.find", "unity.gameobject.set_parent",
            "unity.package.add", "unity.package.remove",
            "unity.prefab.apply_overrides", "unity.prefab.create_from_gameobject",
            "unity.prefab.create_variant", "unity.prefab.instantiate",
            "unity.prefab.open_contents", "unity.prefab.revert_overrides",
            "unity.prefab.save_contents", "unity.prefab.unpack",
            "unity.property.get", "unity.property.set",
            "unity.scene.close", "unity.scene.create",
            "unity.scene.open", "unity.scene.save",
            "unity.script.compile", "unity.script.create",
            "unity.script.create_from_template",
            "unity.transform.set",
        };

        private static readonly string[] ReconcilableIds =
        {
            "unity.scene.create", "unity.gameobject.create",
            "unity.gameobject.delete", "unity.component.add",
            "unity.component.remove", "unity.prefab.create_from_gameobject",
            "unity.prefab.instantiate", "unity.prefab.unpack",
            "unity.prefab.create_variant", "unity.prefab.open_contents",
            "unity.prefab.save_contents", "unity.asset.create_material",
            "unity.asset.create_scriptable_object", "unity.asset.move",
            "unity.asset.copy", "unity.asset.delete",
            "unity.script.create_from_template", "unity.script.create",
            "unity.package.add", "unity.package.remove",
        };

        private static FaultInjectionManifest Load() =>
            FaultInjectionManifest.Load();

        [Test]
        public void Manifest_Loads_AtExpectedSchema()
        {
            var m = Load();
            Assert.AreEqual(1, m.FormatVersion);
            Assert.AreEqual("T-W4.6-14", m.Ticket);
            Assert.That(m.FaultPoints, Is.EquivalentTo(new[]
            {
                "preflight", "journal-append", "pre-mutation", "post-mutation",
                "outcome-publish", "cache-write", "domain-reload",
                "process-kill",
            }));
            Assert.That(m.RestartModes, Is.EqualTo(new[]
            {
                "same-session", "new-session", "process",
            }));
            Assert.That(m.Verdicts, Is.EquivalentTo(new[]
            {
                "reexecute", "adopted", "needs-review", "resume",
                "refused", "undecided",
            }));
        }

        [Test]
        public void Manifest_OperationSet_IsTheStandardCatalog()
        {
            var m = Load();
            var ids = m.Operations.Select(o => o.Id).ToList();
            Assert.AreEqual(ids.Count, ids.Distinct().Count(),
                "duplicate Operation ids in the manifest");
            Assert.That(ids, Is.EquivalentTo(StandardOperationIds),
                "the manifest must cover every standard Operation");
            Assert.AreEqual(32,
                m.Operations.Count(o => o.Mutation), "mutation rows");
            Assert.AreEqual(5,
                m.Operations.Count(o => !o.Mutation), "excluded rows");
        }

        [Test]
        public void Manifest_PolicyFlags_MatchTheCatalog()
        {
            var m = Load();
            foreach (var op in m.Operations)
            {
                Assert.That(
                    new[] { "idempotent", "reconcilable", "unsafe" },
                    Does.Contain(op.Idempotency), op.Id);
                Assert.That(
                    new[] { "immediate", "waitable" },
                    Does.Contain(op.ExecutionMode), op.Id);
                if (op.Mutation)
                {
                    var expected = ReconcilableIds.Contains(op.Id)
                        ? "reconcilable" : "idempotent";
                    Assert.AreEqual(expected, op.Idempotency, op.Id);
                }
            }
            Assert.That(
                ReconcilableIds, Is.EquivalentTo(
                    m.Operations
                        .Where(o => o.Idempotency == "reconcilable")
                        .Select(o => o.Id)),
                "the Reconcilable set is exactly SPEC §F5's twenty");
        }

        [Test]
        public void Manifest_Completeness_NoSilentOmissions()
        {
            var m = Load();
            var missing = m.Cells()
                .Where(c => c.cell.Status == "missing")
                .Select(c => c.op.Id + " " + c.fault + " " + c.mode)
                .ToList();
            Assert.AreEqual(0, missing.Count,
                "unenumerated cells: " + string.Join(", ", missing));
            // 32 mutation ops x (6 boundary x 3 modes + 2 mechanism cells)
            Assert.AreEqual(32 * (6 * 3 + 2), m.Cells().Count());
        }

        [Test]
        public void Manifest_MechanismFaults_CarryOnlyTheirImpliedMode()
        {
            var m = Load();
            foreach (var op in m.Operations.Where(o => o.Mutation))
            {
                foreach (var mech in FaultInjectionManifest.MechanismFaultModes)
                {
                    Assert.IsTrue(op.Cells.ContainsKey(mech.Key),
                        op.Id + ": missing " + mech.Key);
                    Assert.That(op.Cells[mech.Key].Keys,
                        Is.EquivalentTo(new[] { mech.Value }),
                        op.Id + ": " + mech.Key + " only exists under " +
                        mech.Value + " — the injection is the boundary");
                }
                foreach (var fault in FaultInjectionManifest.BoundaryFaultPoints)
                {
                    Assert.That(op.Cells[fault].Keys,
                        Is.EquivalentTo(m.RestartModes),
                        op.Id + ": " + fault);
                }
            }
        }

        [Test]
        public void Manifest_Verdicts_AreLegalForTheDeclaredPolicy()
        {
            var m = Load();
            var allowed = new HashSet<string>(
                new[] { "executed", "inferred", "deferred", "unsupported" });
            foreach (var (op, fault, mode, cell) in m.Cells())
            {
                Assert.IsTrue(m.Verdicts.Contains(cell.Verdict),
                    op.Id + " " + fault + "/" + mode + ": unknown verdict '" +
                    cell.Verdict + "'");
                Assert.IsTrue(allowed.Contains(cell.Status),
                    op.Id + " " + fault + "/" + mode + ": unknown status '" +
                    cell.Status + "'");
                if (cell.Status != "executed")
                {
                    Assert.IsFalse(string.IsNullOrEmpty(cell.Reason),
                        op.Id + " " + fault + "/" + mode + ": " +
                        cell.Status + " cells must carry a reason");
                }
                if (cell.Verdict == "undecided")
                {
                    Assert.AreEqual("deferred", cell.Status,
                        op.Id + " " + fault + "/" + mode +
                        ": undecided is a deferred exact-row placeholder, never an executable verdict");
                    Assert.IsNull(cell.Harness,
                        op.Id + " " + fault + "/" + mode +
                        ": undecided must not claim harness coverage");
                }
                else if (op.Idempotency == "idempotent")
                {
                    Assert.That(new[] { "reexecute", "resume", "refused" },
                        Does.Contain(cell.Verdict),
                        op.Id + " " + fault + "/" + mode +
                        ": an Idempotent Operation never adopts or reviews " +
                        "— it re-executes, resumes or is refused by the " +
                        "§G2 cross-check");
                }
            }
        }

        [Test]
        public void Manifest_Exclusions_CarryReasons_AndNoCells()
        {
            var m = Load();
            foreach (var op in m.Operations.Where(o => !o.Mutation))
            {
                Assert.IsFalse(string.IsNullOrEmpty(op.ExclusionReason),
                    op.Id + ": excluded rows must say why");
                Assert.AreEqual(0, op.Cells.Count,
                    op.Id + ": an excluded Operation has no cells");
            }
        }
    }
}
