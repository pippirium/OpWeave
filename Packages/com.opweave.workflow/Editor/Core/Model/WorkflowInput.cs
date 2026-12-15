#nullable enable

namespace OpWeave.Core.Model
{
    /// <summary>
    /// A workflow input <c>{id, type, required, default?, description?}</c>: an argument
    /// injected from outside (SPEC §A6). <see cref="Default"/> is the value used when a
    /// Run supplies no input value; it does not change the supply-source count of the
    /// bound ports (SPEC §A6).
    /// </summary>
    /// <remarks>
    /// SPEC §A2 member presence: <see cref="Description"/> carries an internal
    /// explicit-null marker the serializer records; a non-null description always
    /// means Present, so the marker only separates an explicit JSON null from an
    /// absent member. The <c>default</c> member's absent-vs-null distinction is
    /// already carried by <see cref="Default"/> being a <see cref="JsonValue"/>.
    /// </remarks>
    public sealed record WorkflowInput(
        string Id,
        string Type,
        bool Required,
        JsonValue? Default = null,
        string? Description = null)
    {
        internal MemberPresence DescriptionPresence { get; init; }
    }
}
