# Changelog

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
