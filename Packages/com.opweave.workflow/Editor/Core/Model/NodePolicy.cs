#nullable enable

namespace OpWeave.Core.Model
{
    /// <summary>
    /// Per-node execution policy overrides (SPEC §A1): an optional step timeout in
    /// seconds and an optional maximum attempt count.
    /// </summary>
    /// <remarks>
    /// SPEC §A2 member presence: each scalar carries an internal explicit-null
    /// marker the serializer records; a non-null value always means Present, so
    /// the marker only separates an explicit JSON null from an absent member.
    /// An all-defaults policy — every member absent or explicitly null — is the
    /// same canonical state as an absent <c>policy</c> member (SPEC §A4, OD-08).
    /// </remarks>
    public sealed record NodePolicy(int? TimeoutSeconds, int? MaxAttempts)
    {
        internal MemberPresence TimeoutSecondsPresence { get; init; }
        internal MemberPresence MaxAttemptsPresence { get; init; }
    }
}
