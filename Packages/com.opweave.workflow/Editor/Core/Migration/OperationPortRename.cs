#nullable enable

namespace OpWeave.Core.Migration
{
    /// <summary>
    /// Which family of ports an <see cref="OperationPortRename"/> renames
    /// (SPEC §A7): data <see cref="Input"/> ports (workflow
    /// <c>dataEdges.to</c>/<c>inputBindings.to</c> references),
    /// <see cref="Output"/> ports (<c>dataEdges.from</c>/<c>outputs.from</c>)
    /// and <see cref="Control"/> ports (<c>controlEdges</c>
    /// <c>fromPort</c>).
    /// </summary>
    public enum OperationPortKind
    {
        /// <summary>An input port of the Operation.</summary>
        Input,

        /// <summary>An output port of the Operation.</summary>
        Output,

        /// <summary>A control-flow output port of the Operation.</summary>
        Control,
    }

    /// <summary>
    /// One external port rename an Operation-version migration step performs
    /// (SPEC §A7): the port the workflow referenced as
    /// <see cref="From"/> on the migration-source version is referenced as
    /// <see cref="To"/> on the migrated version. An Operation whose migration
    /// renames ports declares every rename through
    /// <see cref="IOperationMigrationPortRenames"/> — implemented alongside
    /// <see cref="IOperationMigration"/> — so the framework can rewrite the
    /// surrounding workflow's edge references when the node is upgraded.
    /// </summary>
    /// <remarks>
    /// <see cref="From"/> must name a port of kind <see cref="Kind"/> that the
    /// migration-source version actually declared; duplicate or contradictory
    /// entries (the same <see cref="Kind"/>+<see cref="From"/> twice, or a
    /// <see cref="From"/> that matches no declared port of the source version)
    /// are invalid declarations and the framework refuses the migration step
    /// (OW-WF-007).
    /// </remarks>
    public sealed record OperationPortRename(
        OperationPortKind Kind, string From, string To);
}
