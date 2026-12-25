#nullable enable

namespace OpWeave.Core.Compiler
{
    /// <summary>
    /// The authored source of a Plan step that linking a subworkflow produced
    /// (SPEC §D9 item 10, §N.5.4):
    /// <c>&lt;canonical child workflowPath&gt;#&lt;childNodeId&gt;</c>. For display and
    /// audit only.
    /// </summary>
    public sealed record PlanSourceMapEntry(int StepIndex, string SourcePath);
}
