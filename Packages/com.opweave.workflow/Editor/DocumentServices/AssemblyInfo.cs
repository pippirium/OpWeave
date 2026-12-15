#nullable enable

using System.Runtime.CompilerServices;

// OpWeave.DocumentServices is the internal, presentation-neutral document
// seam (T-W5.3-17): the Graph Toolkit surface consumes it, and its own
// test assembly exercises it. The two GTK grants exist because the moved
// code stays internal and the GTK adapter + its equivalence tests program
// against it directly. Nothing else sees inside; there is no public
// extension surface (SPEC §H7 item 3, §0.6 SG-17).
[assembly: InternalsVisibleTo("OpWeave.DocumentServices.Tests")]
[assembly: InternalsVisibleTo("OpWeave.GraphToolkit")]
[assembly: InternalsVisibleTo("OpWeave.GraphToolkit.Tests")]
// T-W5.1-04 (SPEC §H9): the legacy document lane implements
// DocumentSyncSurface and drives DocumentSyncWorkflow / WorkflowDocumentFile /
// the session and seed types directly — the same internal seam the Graph
// Toolkit lane binds, never a second orchestration. Its EditMode test
// assembly exercises the lane through that seam.
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor")]
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor.Tests")]
