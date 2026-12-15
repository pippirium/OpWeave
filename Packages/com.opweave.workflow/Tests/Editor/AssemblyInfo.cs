#nullable enable

using System.Runtime.CompilerServices;

// The Graph Toolkit EditMode suite lives in its own assembly so that the
// OpWeave.UnityAdapter.Tests asmdef carries no reference to
// OpWeave.GraphToolkit, which compiles only on Unity 6000.5+; the Graph
// Toolkit tests still reuse the shared internal fixtures
// (RunnerHostFixture, EditorProcessHarness). DocumentServices.Tests gets
// the same fixture access on every supported Editor.
[assembly: InternalsVisibleTo("OpWeave.GraphToolkit.Tests")]
[assembly: InternalsVisibleTo("OpWeave.DocumentServices.Tests")]
// T-W5.1-06: the legacy execution tests reuse the same RunnerHostFixture
// and its operations; this is a test-only grant and exposes no production
// API.
[assembly: InternalsVisibleTo("OpWeave.LegacyEditor.Tests")]
