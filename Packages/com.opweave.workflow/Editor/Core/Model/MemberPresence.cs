#nullable enable

namespace OpWeave.Core.Model
{
    /// <summary>
    /// The lexical presence state of an optional workflow document member
    /// (SPEC §A2 member presence, 2026-11-27 owner decision OD-08):
    /// <see cref="Absent"/> — the member was not written; <see cref="Null"/> —
    /// the member was written as the JSON literal <c>null</c>; or
    /// <see cref="Present"/> — the member was written with a real value, an
    /// empty <c>[]</c> or <c>{}</c> included. Presence is persistence
    /// fidelity only: it is internal to the document model, never part of the
    /// wire contract, and the §A4 canonical form, <c>WorkflowHash</c>,
    /// <c>ResolvedWorkflow</c> and planHash keep normalizing
    /// execution-equivalent states to identical bytes.
    /// </summary>
    /// <remarks>
    /// <see cref="WorkflowDocument"/> and <see cref="NodeModel"/> store the
    /// normalized tri-state computed by
    /// <see cref="WorkflowDocument.Create"/>; the mutable input types
    /// (<see cref="WorkflowDocumentData"/>, <see cref="NodeData"/>) and the
    /// records that carry per-member presence (<see cref="NodePolicy"/>,
    /// <see cref="WorkflowInput"/>, <see cref="WorkflowOutput"/>) hold the
    /// explicit-null marker the serializer records — a non-null member value
    /// always means <see cref="Present"/>, so on those types only
    /// <see cref="Absent"/> and <see cref="Null"/> are meaningful states of
    /// the marker itself.
    /// </remarks>
    internal enum MemberPresence
    {
        Absent = 0,
        Null = 1,
        Present = 2,
    }
}
