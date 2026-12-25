#nullable enable

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// Reads the saved child workflow files a <c>core.subworkflow</c> node
    /// references (SPEC §D9). Core touches no project files: the host supplies
    /// the reader, and without one no child resolves.
    /// </summary>
    internal interface IChildWorkflowSource
    {
        /// <summary>
        /// The content currently saved at <paramref name="workflowPath"/>, a
        /// project-root-relative path below <c>Assets/</c> or <c>Packages/</c>
        /// without an empty or <c>..</c> segment. A file that does not exist,
        /// cannot be read, or leaves the project once links are resolved is a
        /// failure, never an exception; the compiler reports it as OW-VAL-016
        /// with the failure's messages as the hint.
        /// </summary>
        Result<ChildWorkflowText> Read(string workflowPath);
    }

    /// <summary>
    /// One child file as read: its text, and the one canonical path every
    /// spelling of that file shares.
    /// </summary>
    internal sealed record ChildWorkflowText(string CanonicalPath, string Json);
}
