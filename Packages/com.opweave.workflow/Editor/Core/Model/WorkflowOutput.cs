#nullable enable

namespace OpWeave.Core.Model
{
    /// <summary>
    /// A workflow output <c>{id, from:{node,port}, description?}</c>: a value published
    /// as a Run result on <c>get_run_status</c> (SPEC §A6).
    /// </summary>
    /// <remarks>
    /// SPEC §A2 member presence: <see cref="Description"/> carries an internal
    /// explicit-null marker the serializer records; a non-null description always
    /// means Present, so the marker only separates an explicit JSON null from an
    /// absent member.
    /// </remarks>
    public sealed record WorkflowOutput(string Id, PortRef From, string? Description = null)
    {
        internal MemberPresence DescriptionPresence { get; init; }
    }
}
