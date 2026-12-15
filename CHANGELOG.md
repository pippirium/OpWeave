# Changelog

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
