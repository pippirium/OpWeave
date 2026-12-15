#nullable enable

// T-W2.10-06 [Core] tests: the extension-harness closure audit's residual
// Core rows — a provider whose Codec fails the §B7.1 contract probe is
// rejected at registration and its Type ID stays unresolvable (the
// "rejected extension leaves no usable artifacts" row at the type
// registry layer), and a removed provider's Type IDs resolve to
// OW-TYPE-001 rather than any stale artifact.
using System;
using System.Collections.Generic;
using NUnit.Framework;
using OpWeave.Core;

namespace OpWeave.Core.Tests
{
    /// <summary>
    /// Type-registry closure rows of the EXT-04 audit (SPEC §X.6, §B7.1).
    /// </summary>
    internal sealed class ExtensionHarnessClosureTests
    {
        private sealed class PassthroughCodec : IValueCodec
        {
            public IReadOnlyList<Diagnostic> Validate(JsonValue value, PortConstraints? constraints) =>
                Array.Empty<Diagnostic>();

            public JsonValue Normalize(JsonValue value) => value;
        }

        // Violates the §B7.1 contract on an accepted probe: Validate
        // accepts every value and Normalize then throws, which is exactly
        // the CodecContractProbe rejection path.
        private sealed class ThrowingCodec : IValueCodec
        {
            public IReadOnlyList<Diagnostic> Validate(JsonValue value, PortConstraints? constraints) =>
                Array.Empty<Diagnostic>();

            public JsonValue Normalize(JsonValue value) =>
                throw new InvalidOperationException("codec contract broken");
        }

        private static TypeDefinition Def(string id, IValueCodec codec) =>
            new TypeDefinition(
                id, TypeKind.Primitive, 0, Array.Empty<string>(),
                null, "test type", codec);

        private sealed class FakeProvider : ITypeProvider
        {
            private readonly TypeDefinition[] _definitions;

            internal FakeProvider(params TypeDefinition[] definitions) => _definitions = definitions;

            public IEnumerable<TypeDefinition> GetTypes() => _definitions;
        }

        private static Result<TypeDefinition> Resolve(TypeRegistryBuildResult result, string id) =>
            result.Registry.Resolve(TypeRef.Parse(id).Value!);

        [Test]
        public void CodecFailingTheContractProbeIsRejectedAndUnresolvable()
        {
            var result = TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    "bad.types",
                    new FakeProvider(
                        Def("bad.Widget", new ThrowingCodec()),
                        Def("bad.Another", new ThrowingCodec())),
                    OperationOrigin.Custom),
                new TypeProviderCandidate(
                    "good.types",
                    new FakeProvider(Def("good.Widget", new PassthroughCodec())),
                    OperationOrigin.Custom),
            });

            var violations = 0;
            foreach (var failure in result.Failures)
            {
                if (failure.Kind == TypeRegistryFailureKind.CodecContractViolation)
                {
                    violations++;
                    Assert.AreEqual("bad.types", failure.ProviderId);
                }
            }
            Assert.AreEqual(2, violations,
                "both of the bad provider's definitions must be rejected");

            foreach (var id in new[] { "bad.Widget", "bad.Another" })
            {
                var resolved = Resolve(result, id);
                Assert.IsFalse(resolved.Ok, "a rejected type must not resolve: " + id);
                Assert.AreEqual(ErrorCodes.OW_TYPE_001, resolved.Diagnostics[0].Code);
            }
            Assert.IsTrue(Resolve(result, "good.Widget").Ok,
                "an unrelated provider's types are unaffected");
        }

        [Test]
        public void RemovedProviderLeavesNoResolvableTypes()
        {
            var withExtension = TypeRegistryBuilder.Build(new[]
            {
                new TypeProviderCandidate(
                    "gone.types",
                    new FakeProvider(Def("gone.Widget", new PassthroughCodec())),
                    OperationOrigin.Custom),
            });
            Assert.IsTrue(Resolve(withExtension, "gone.Widget").Ok);

            // The extension was removed: the same build without its
            // candidate answers OW-TYPE-001 — never a stale artifact.
            var withoutExtension = TypeRegistryBuilder.Build(
                Array.Empty<TypeProviderCandidate>());
            var resolved = Resolve(withoutExtension, "gone.Widget");
            Assert.IsFalse(resolved.Ok);
            Assert.AreEqual(ErrorCodes.OW_TYPE_001, resolved.Diagnostics[0].Code);
        }
    }
}
