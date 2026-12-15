#nullable enable

// T-W2.10-06 [Edit] fixture: the [OpWeaveTypeProvider] the closure
// fixture assembly ships on public contracts alone. It offers one real
// Type ID bound to the CLR codec, so the harness's type snapshot —
// built through the same SPEC §C3 stages 1–5 the Registry uses —
// resolves it through the same provider path an admitted extension's
// would take. Sitting inside com.opweave.workflow, the assembly
// resolves OperationOrigin.Standard and binds its Provider ID by CLR
// name, not by manifest.
using System;
using System.Collections.Generic;
using OpWeave.Core;

namespace OpWeave.ExtensionClosure.Fixture
{
    /// <summary>
    /// The fixture's TypeProvider: one Type ID
    /// (<c>test.fixture.closure.pose</c>) carried by
    /// <see cref="ClosurePoseCodec"/>.
    /// </summary>
    [OpWeaveTypeProvider]
    public sealed class ClosureTypeProvider : ITypeProvider
    {
        /// <summary>The Type ID the provider offers.</summary>
        public const string PoseTypeId = "test.fixture.closure.pose";

        public IEnumerable<TypeDefinition> GetTypes() => new[]
        {
            new TypeDefinition(
                PoseTypeId, TypeKind.Value, 0,
                Array.Empty<string>(), null, "A closure fixture pose.",
                ClosurePoseCodec.Instance),
        };
    }
}
