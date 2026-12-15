#nullable enable

using System.Collections.Generic;

namespace OpWeave.Core.Migration
{
    /// <summary>
    /// The public SPEC §A7 migration-metadata contract: the declaration of
    /// the external port renames one Operation-version migration step
    /// performs. An Operation class implements this interface alongside
    /// <see cref="IOperationMigration"/> when its migration upgrades nodes —
    /// the node-only public <see cref="IOperationMigration.Migrate"/>
    /// signature cannot carry the renames the surrounding workflow references
    /// (SPEC §A7 item 2), so the implementing Operation declares them here
    /// (SPEC §C0.1 additive extension contract, 2026-11-27 OD-05).
    /// </summary>
    /// <remarks>
    /// The §A7 contract requires an explicit declaration for every Operation
    /// that carries a migration: an empty list means "this step renames no
    /// ports" and an Operation that declares nothing fails closed — the
    /// framework refuses the step (OW-WF-007) rather than leaving stale
    /// workflow port references behind. Duplicate or contradictory entries
    /// (the same Kind+From twice, or a From naming a port the source version
    /// never declared) are invalid declarations and are refused the same
    /// way.
    /// </remarks>
    public interface IOperationMigrationPortRenames
    {
        /// <summary>
        /// The external port renames the implementing Operation's migration
        /// step performs; never null — an empty list declares "no renames".
        /// </summary>
        IReadOnlyList<OperationPortRename> PortRenames { get; }
    }
}
