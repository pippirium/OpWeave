#nullable enable

using System.Runtime.CompilerServices;

// OpWeave.LegacyEditor has no public types (SPEC §0.5, §H9 構成 1) — the
// EditMode test assemblies drive the window, the lane adapter and the
// command layer directly through these grants. The Graph Toolkit test grant
// is required for the gated coexistence regression that opens both lanes.
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor.Tests")]
[assembly: InternalsVisibleTo("OpWeave.GraphToolkit.Tests")]
