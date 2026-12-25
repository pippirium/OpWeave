# Changelog

## 0.1.5 - 2026-12-25

- Added `core.subworkflow`, the 37th standard Operation: one node calls another saved workflow of the project. The inputs and outputs of the child become typed ports, and its steps run as part of the parent Run with the same permission, approval, Dry Run, cancellation and recovery rules.
- Both graph editors show and connect the ports of the child. Values and connections of a port that no longer exists are kept and marked.
- Workflow input defaults are now used when an input is omitted. A required input without a value is refused before anything runs (OW-VAL-008), and so is a required port that is fed by an empty optional input (OW-VAL-005). Some workflows that ran before can be refused or give a different result.
- After the upgrade, unfinished v0.1.4 Runs with standard steps left do not go on (OW-RUN-011), and a planHash from v0.1.4 is not accepted (OW-RUN-003). Finish or cancel the Runs before, and validate again.
- Dry Run no longer refuses steps that open Prefab contents or work in them, or asset find, move and delete steps inside the allowed paths.
- A Run that goes on after a domain reload or an Editor restart keeps the types of its workflow inputs and does not use object handles of a closed Editor.
- Graph Toolkit editor: live validation no longer adds undo steps, an open window shows new diagnostics at once, and values and wires stay when a graph loads before the Operation list is ready.
- Export refuses to overwrite the open graph's own workflow file or graph asset through a linked folder. A refused Run shows its error code and reason. Setup Project says why the sample workflow could not be created when its path is refused or the file is busy.

### Known limitations

- One level of workflow calls only. OpWeave does not tell the user that a child changed since the last validation.
- The graph editors cannot pass values for workflow inputs, so they cannot start a workflow with a required input that has no default.
- Dry Run refuses most steps that create, copy or move an asset into a folder that an earlier step of the same workflow creates (OW-UNITY-005), although a Run can complete.
- The Graph Toolkit editor uses internal members of Unity's Graph Toolkit. This was confirmed only on Unity 6000.5.11f1.
- After startup, the Operation list can stay unavailable. This was seen when Unity stayed in the background after startup. Validation and Runs are refused until the list is ready. Opening an OpWeave window helped in some test runs and not in others.
- Opening a `.opweave.json` file from the Project window can open the script editor of Unity instead of the OpWeave editor. Use `Open...` in `Window > OpWeave > Workflow Editor`.
- Unsaved edits are not recovered after an Editor restart. They are kept during a domain reload in the same session.
- Support covers only Windows 11 x64 with Unity Editor 6000.0.67f1 and 6000.5.11f1. Graph Toolkit assets are not claimed portable across Editor versions.

### Deferred scope

Deeper nesting, conditional, loop and parallel execution, Blueprint execution, workflow-wide rollback, recovery of unsaved edits after an Editor restart, and macOS support are not part of v0.1.5.

See docs/releases/v0.1.5.md for support, provenance, and verification details.

## 0.1.4 - 2026-12-17

- Enabled the document-native GraphView workflow editor on both exact supported Windows Unity Editors, while preserving the existing Graph Toolkit lane on Unity 6000.5.11f1.
- Added persisted node layout positions, multi-document window isolation, Workflow Inputs/Outputs and `inputBindings` editing, and document-scoped Undo/Redo for admitted workflow edits.
- Preserved the shared save, validation, run-acceptance, approval, Registry, and JSON interoperability contracts; no new public API, Agent approval capability, file format, or implicit autosave was added.
- Added dual-host interactive, regression, coexistence, and performance evidence for the exact candidate. Performance numbers are measurements only and are not an optimization or regression-significance claim.
- Completed the PERSIST-03 detailed design as a design ticket only. Editor-restart recovery for unsaved buffers remains unimplemented and outside v0.1.4.

### Known limitations

- Editor-restart recovery for unsaved, never-published dirty edits remains outside v0.1.4. Same-session domain-reload document preservation is retained.
- Physical macOS lock verification remains owner-run and deferred/post-v1 under SPEC T.4 L-14.
- Cold Editor startup under heavy host contention can delay shared Registry publication beyond the interactive harness's initial 120-second poll. The failure mode is fail-closed and self-heals when the deferred startup hook runs; this is recorded as a non-blocking startup-latency limitation.
- The performance harness cannot measure OS process memory through Unity's Mono/IL2CPP `Process.PrivateMemorySize64`/`WorkingSet64` implementation on Windows; zero values are unavailable measurements, not actual memory use.
- Support claims cover only Windows 11 x64 with Unity Editor 6000.0.67f1 and 6000.5.11f1. Native Graph Toolkit serialized assets are not claimed portable across Editor versions.

### Deferred scope

PERSIST-03 production recovery implementation, macOS physical acceptance, copy/paste, automatic layout, grouping/comments/minimap, multi-select convenience operations, performance optimization, and the previously deferred conditional/loop/parallel, sub-workflow, Blueprint and workflow-wide rollback scope are not part of v0.1.4.

See docs/releases/v0.1.4.md for support, provenance, and verification details.

## 0.1.3 - 2026-12-15

- Compile recovery across an Editor process boundary now requires positive durable completion evidence. When evidence is absent, OpWeave moves the run to NeedsReview rather than guessing success, failure, or retry; retry or abort remains a human decision.
- Recovery now checks the recorded six-key environment against the expected state and fails closed to NeedsReview on mismatch or capture failure.
- Verified on Windows 11 x64 with Unity Editor 6000.0.67f1 and 6000.5.11f1. Graph Toolkit authoring is available on the 6000.5+ lane; Unity 6000.0 uses the legacy editor.
- Verification tooling fixes cover the Windows UPM child environment and strict evidence closeout; these are not user-facing package features.

### Known limitations

- In the GTK lane, unsaved, never-published dirty graph edits can be lost across domain reload or Editor restart. v0.1.3 does not provide general Editor-restart recovery for unsaved buffers. Legacy GUI-L1 same-session domain-reload preservation remains required.
- Physical macOS file-lock verification is post-v1 under SPEC T.4 L-14, separate from #813.
- Support claims cover only Windows 11 x64 and the two exact Unity Editor versions above. Native Graph Toolkit serialized assets are not claimed portable across Editor versions.

### Deferred scope

Preserve the #813 deferrals: never-admitted PREV/DIAG/AGENT enhancements; GTK and lane-neutral GUI-01/02 portions; GUI-03/04/05; PERF; OPS; DEV; and post-probe PERSIST-03 implementation. The five GAP-E* residues remain separate v0.1.4+ planning inputs. Deferred items are not presented as implemented or non-applicable.

See docs/releases/v0.1.3.md for support, provenance, and verification details.
