#nullable enable

// T-W2.10-06 [Edit] tests: the §X.5 / §X.6 / §M.6 harness lifecycle rows
// exercised through public contracts only — this assembly is nobody's
// friend (no InternalsVisibleTo names it), the same visibility an external
// extension author's own contract-test assembly has. Every run goes
// through OperationTestHarness / OperationContract exactly as SPEC §M.6
// publishes them; nothing here can see HarnessTypes, the Registry or any
// other internal.
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Testing;
using UnityEditor;
using UnityEditor.SceneManagement;

namespace OpWeave.ExtensionClosure.Fixture
{
    /// <summary>
    /// The public-contracts-only closure of the external-extension harness
    /// lifecycle: registration is proven by the fixture's own provider
    /// reaching the harness's type snapshot (the §X.6 contract), execution
    /// by <see cref="OperationTestHarness.Run"/> (the §M.6 contract) and
    /// the negative rows by the fail-closed answers the same public
    /// surface gives.
    /// </summary>
    internal sealed class PublicContractClosureTests
    {
        private const string EmbeddedExtensionOperation = "com.opweave.fixture.valid.op";
        private const string MakePoseId = "test.fixture.closure.make_pose";
        private const string ProbeNullId = "test.fixture.closure.probe_null";

        private static readonly JsonValue s_position =
            JsonValue.Parse("{\"x\":1,\"y\":2,\"z\":3}").Value!;

        private readonly List<OperationTestHarness> _harnesses =
            new List<OperationTestHarness>();

        [SetUp]
        public void SetUp()
        {
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var harness in _harnesses)
            {
                harness.Dispose();
            }
            _harnesses.Clear();
            if (AssetDatabase.IsValidFolder("Assets/OpWeaveTesting"))
            {
                AssetDatabase.DeleteAsset("Assets/OpWeaveTesting");
            }
            AssetDatabase.Refresh();
            EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        private OperationTestHarness Track(OperationTestHarness harness)
        {
            _harnesses.Add(harness);
            return harness;
        }

        // ── Install → registration → execution: an extension Operation
        //    compiled by a package the Editor loaded runs through the
        //    public harness — the row EXT-05 needs no special casing for.
        [Test]
        public void HarnessRun_ExecutesTheEmbeddedExtensionOperation()
        {
            var harness = Track(OperationTestHarness.Create());

            var result = harness.Run(EmbeddedExtensionOperation, new { });

            Assert.That(result.Ok, Is.True,
                () => string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
            Assert.That(
                result.Outputs["done"].ToToken().Value<bool>(), Is.True);
        }

        // ── §X.6: a custom TypeProvider + Codec carried by a compiled
        //    assembly reaches the run — the port's declared Type ID
        //    resolves to the provider's Codec, which converts the input
        //    on the way in and normalizes the output on the way out.
        [Test]
        public void HarnessRun_ResolvesCustomTypedPortsThroughTheRegisteredCodec()
        {
            var harness = Track(OperationTestHarness.Create());

            var result = harness.Run(
                MakePoseId, new { position = s_position });

            Assert.That(result.Ok, Is.True,
                () => string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
            var pose = (JObject)result.Outputs["pose"].ToToken();
            Assert.That(pose["x"]!.Value<double>(), Is.EqualTo(2.0));
            Assert.That(pose["y"]!.Value<double>(), Is.EqualTo(3.0));
            Assert.That(pose["z"]!.Value<double>(), Is.EqualTo(4.0));
        }

        // ── SPEC §0.4 / §X.5: Missing and an explicit JSON null stay
        //    distinct through the harness input contract — the same
        //    answer a real run's input binding gives.
        [Test]
        public void HarnessRun_DistinguishesExplicitNullFromMissing()
        {
            var harness = Track(OperationTestHarness.Create());

            var missing = harness.Run(ProbeNullId, new { });
            var explicitNull = harness.Run(
                ProbeNullId, new { opt = (object?)null });
            var value = harness.Run(
                ProbeNullId, new { opt = s_position });

            Assert.That(missing.Ok, Is.True);
            Assert.That(
                missing.Outputs["state"].ToToken().Value<string>(),
                Is.EqualTo("missing"));
            Assert.That(explicitNull.Ok, Is.True);
            Assert.That(
                explicitNull.Outputs["state"].ToToken().Value<string>(),
                Is.EqualTo("null"));
            Assert.That(value.Ok, Is.True);
            Assert.That(
                value.Outputs["state"].ToToken().Value<string>(),
                Is.EqualTo("value"));
        }

        // ── §M.6 item 2: the contract assertions hold a custom Operation
        //    with custom-typed ports to the same contract as a standard
        //    one — Descriptor validity, declared Idempotency, Undo and the
        //    declared-effects boundary.
        [Test]
        public void ContractAssertions_HoldForTheFixtureOperation()
        {
            var inputs = new { position = s_position };

            Assert.DoesNotThrow(() =>
                OperationContract.AssertDescriptorValid(MakePoseId));
            Assert.DoesNotThrow(() =>
                OperationContract.AssertIdempotency(MakePoseId, inputs));
            Assert.DoesNotThrow(() =>
                OperationContract.AssertUndo(MakePoseId, inputs));
            Assert.DoesNotThrow(() =>
                OperationContract.AssertDeclaredEffectsOnly(MakePoseId, inputs));
        }

        // ── Negative: explicit null on a non-Nullable custom port fails
        //    the step closed — never pass evidence. The refusal's shape
        //    is the harness's own: ClosurePoseCodec.FromJson throws on the
        //    JSON null and the step context wraps that throw as
        //    OW-RUN-007. A real run's input validation answers the same
        //    value with the codec's own OW-TYPE-003 instead, so this row
        //    proves the fail-closed outcome, not the diagnostic a Runner
        //        would emit.
        [Test]
        public void HarnessRun_RefusesExplicitNullOnANonNullableCustomPort()
        {
            var harness = Track(OperationTestHarness.Create());

            var result = harness.Run(
                MakePoseId, new { position = (object?)null });

            Assert.That(result.Ok, Is.False);
            Assert.That(
                result.Diagnostics.Any(d => d.Code == "OW-RUN-007"), Is.True,
                () => string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
        }

        // ── Negative: a required custom-typed input never supplied is
        //    OW-RUN-007 before Execute — the Missing-on-required form of
        //    the same contract.
        [Test]
        public void HarnessRun_RefusesAMissingRequiredInput()
        {
            var harness = Track(OperationTestHarness.Create());

            var result = harness.Run(MakePoseId, new { });

            Assert.That(result.Ok, Is.False);
            Assert.That(
                result.Diagnostics.Any(d => d.Code == "OW-RUN-007"), Is.True,
                () => string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
        }

        // ── Negative: an Operation ID no loaded class ships is OW-OP-001
        //    — the "removed extension" shape: nothing that is not compiled
        //        in can produce pass evidence.
        [Test]
        public void HarnessRun_RefusesAnOperationIdNobodyShips()
        {
            var harness = Track(OperationTestHarness.Create());

            var result = harness.Run("test.fixture.closure.absent", new { });

            Assert.That(result.Ok, Is.False);
            Assert.That(
                result.Diagnostics.Any(d => d.Code == "OW-OP-001"), Is.True,
                () => string.Join("; ", result.Diagnostics.Select(
                    d => d.Code + " " + d.Message)));
        }

        // ── The independence claim itself: this fixture assembly is
        //    nobody's InternalsVisibleTo friend, so everything above is
        //        public-contracts-only by construction, not by discipline.
        [Test]
        public void FixtureAssembly_UsesPublicContractsOnly()
        {
            var hosts = new (string Name, Assembly Assembly)[]
            {
                ("OpWeave.Core", typeof(JsonValue).Assembly),
                ("OpWeave.UnityAdapter", typeof(OpWeave.UnityAdapter.IRefResolver).Assembly),
                ("OpWeave.Testing", typeof(OperationTestHarness).Assembly),
            };
            var self = GetType().Assembly.GetName().Name;
            foreach (var host in hosts)
            {
                var friends = host.Assembly
                    .GetCustomAttributes(typeof(InternalsVisibleToAttribute), false)
                    .Cast<InternalsVisibleToAttribute>()
                    .Select(a => a.AssemblyName)
                    .ToList();
                Assert.That(friends, Does.Not.Contain(self),
                    host.Name + " must not expose internals to " + self);
            }
        }
    }
}
