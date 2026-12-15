#nullable enable

using System.Collections.Generic;

namespace OpWeave.Core.Migration
{
    /// <summary>
    /// One registered Operation version, optional migration, and explicit
    /// port renames to be applied to the surrounding workflow connections
    /// when the prior version is upgraded. For an Operation with a migration,
    /// PortRenames must be explicitly non-null: empty means no port renames;
    /// null means the Operation has not declared compatibility through the
    /// public <see cref="IOperationMigrationPortRenames"/> contract and the
    /// framework fails closed (SPEC §A7 item 2, 2026-11-27 OD-05).
    /// </summary>
    /// <remarks>
    /// <see cref="Ports"/> carries the declared port names of this registered
    /// version so the framework can reject a rename whose
    /// <see cref="OperationPortRename.From"/> names a port the
    /// migration-source version never declared. A catalog that cannot supply
    /// the inventory leaves it null; the existence check then cannot run and
    /// the remaining declaration checks still apply — producers should
    /// populate it so the SPEC §A7 contradictory-declaration refusal is
    /// enforced end to end.
    /// </remarks>
    internal sealed record RegisteredOperationVersion(
        int Version,
        IOperationMigration? Migration,
        IReadOnlyList<OperationPortRename>? PortRenames = null,
        OperationVersionPorts? Ports = null);
}
