# OpWeave

[日本語](README.ja.md)

OpWeave is a Unity Editor workflow engine: it discovers typed operations, lets you compose them into workflow documents, compiles and executes them, and recovers interrupted runs from durable journals. It ships as the UPM package `com.opweave.workflow` version **0.1.5**, licensed under [Apache License 2.0](LICENSE).

## Windows v1 capabilities

- **Operation catalog** — search built-in and extension operations by type, port compatibility, declared side effects, tags, and origin.
- **Visual workflow authoring** — edit canonical `.opweave.json` workflows in the document-native GraphView editor on both verified Editors; on Unity 6000.5 or newer, the Graph Toolkit lane remains available for `.opweavegraph` assets with separate control-flow and data-flow connections.
- **Canonical workflow documents** — export the authoritative `.opweave.json` document explicitly with **OpWeave > Save Graph JSON**; a graph asset save does not silently rewrite JSON.
- **Workflows that call workflows** — a `core.subworkflow` node calls another saved workflow of the project, one level deep; its inputs and outputs appear as typed ports, and its steps run as part of the calling workflow.
- **Compilation and validation** — deterministic workflow compilation with typed port checking, declared effects, approval requirements, and stable plan hashes.
- **Sequential execution** — ordered step execution that waits for each operation's declared completion condition and records results and diagnostics.
- **Recovery** — durable intent/journal records so an interrupted save or run reconciles to a reviewable state instead of silently losing or duplicating work.
- **Run Viewer** — inspect run state, diagnostics, and pending human approvals through **Window > OpWeave > Runs**.
- **Agent API** — a structured interface for AI agents to discover operations, inspect schemas, validate workflows, execute approved work, and inspect run state.
- **Extensibility** — add project custom operations or install independent UPM operation extensions without modifying OpWeave itself.

## Requirements

- **Operating system:** Windows 11 x64
- **Verified Unity Editors:** 6000.0.67f1 and 6000.5.11f1
- **Package manifest floor:** Unity `6000.0`
- **Graph Toolkit authoring UI:** Unity 6000.5 or newer; the verified configuration is 6000.5.11f1
- **Editor lanes:** the document-native GraphView workflow editor is verified on both Unity 6000.0.67f1 and 6000.5.11f1; Graph Toolkit authoring is additionally verified on Unity 6000.5.11f1.
- macOS and Linux are **not supported in v1** (see Known limitations).

The manifest floor is a compile floor, not the verified support target. Do not treat Graph Toolkit GUI functionality as supported on Unity 6000.0; use the document-native GraphView editor there.

## Installation (Unity Package Manager)

Add the package through a Git URL pinned to the release tag:

1. Open **Window > Package Manager**.
2. Choose **+ > Add package from git URL…**.
3. Enter:

   ```
   https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.5
   ```

The package declares its dependencies (`com.unity.nuget.newtonsoft-json`, `com.unity.nuget.mono-cecil`) so they resolve automatically from the Unity registry.

### Upgrading and installing older versions

To upgrade, change the tag in the Git URL and reinstall or update the package. Release tags are immutable; fixes ship as later versions rather than by moving an existing tag. Before you upgrade from 0.1.4, read "What changed in 0.1.5" below.

Older releases remain available at:

```
https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.4
https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.3
https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.2
https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.1
https://github.com/pippirium/OpWeave.git?path=Packages/com.opweave.workflow#v0.1.0
```

## Using OpWeave

1. Open an existing `.opweave.json` workflow or use **Window > OpWeave > Workflow Editor** to open the document-native GraphView editor. This lane is available on both verified Editors.
2. Search the operation catalog and place operation nodes; connect control-flow edges (execution order) and data ports (typed values). Graph validation reports missing or incompatible connections while you edit. Workflow Inputs, Workflow Outputs, input bindings, node layout, and document-scoped Undo/Redo are supported in the editor.
3. Save explicitly when you want to write the canonical `.opweave.json` document. The editor does not silently autosave workflow content, and Undo/Redo does not write file bytes implicitly.
4. On Unity 6000.5 or newer, you can also use **Assets > Create > OpWeave > Graph** to create a `.opweavegraph` asset and edit it in the Graph Toolkit lane. Use **OpWeave > Save Graph JSON** from the Assets or Tools menu to write the canonical `.opweave.json` workflow document. Creating, renaming, or saving the graph asset never writes that JSON implicitly.
5. Validate and run the workflow through the editor integration or Agent API. Execution waits for each operation's declared completion condition and reports per-step results and diagnostics.
6. Open **Window > OpWeave > Runs** to inspect active and completed runs, diagnostics, and operations waiting for a human approval decision.
7. If a run or JSON save is interrupted, recovery reconciles the durable journal into a reviewable state. Uncertain states surface as needing review; they are never treated as silent successes.

## Standard operations

The built-in catalog covers the Windows v1 Unity Editor operation groups:

- Calling another saved workflow (`core.subworkflow`).
- Scene and GameObject creation, lookup, hierarchy, transform, component, and property operations.
- Prefab creation, instantiation, contents editing, overrides, unpacking, and saving.
- Asset creation, import, move/copy/delete, folder, material, ScriptableObject, and script-template operations.
- Script compilation and Unity package add/remove operations.

Operations declare their inputs, outputs, effects, completion conditions, undo support, and idempotency behavior. Operations that can destroy data, write arbitrary code, or otherwise require review use the human approval flow; agents cannot approve their own approval-requiring work.

## Agent integration

OpWeave exposes a structured Agent API for operation search, operation description, schema retrieval, workflow validation, execution, migration, run status/logs, cancellation, and registry status. When the optional `com.unity.pipeline` **0.9.1-exp.1** package is installed in the using project, the `OpWeave.Pipeline` adapter exposes these commands through Unity's command transport in the `opweave` command group.

The normal agent flow is:

1. `search_operations` to find candidate operations.
2. `describe_operation` to inspect one operation's contract and examples.
3. `validate_workflow` to compile the workflow and obtain diagnostics, effects, approvals, and a plan hash.
4. `execute_workflow` to admit execution, optionally bound to the validated plan hash.
5. `get_run_status` and `get_run_logs` to follow execution to a terminal state.

Business failures are returned in the structured response envelope with `ok: false` and diagnostics; agents should inspect `ok` rather than relying only on transport exit status.

## Custom and external operations

You can extend the catalog without editing `com.opweave.workflow`:

- **Project custom operations** live in Editor-only assemblies in the using project.
- **External operation extensions** are independent UPM packages that carry operations, type providers, codecs, and examples.

An operation implementation normally derives from `OperationBase`, declares its identity with `[OpWeaveOperation(id, version)]`, and builds a matching descriptor that declares ports, effects, completion behavior, undo support, idempotency, examples, and localization. Eligible operations are discovered after compilation/domain reload and are searchable through the same catalog as the built-in operations. Templates are included in the package under `Editor/Templates~`.

## Package structure

| Path | Contents |
| --- | --- |
| `Editor/Core` | Canonical document model, compiler, execution runtime, registry, recovery, policy |
| `Editor/Operations` | Built-in operation implementations |
| `Editor/AgentApi` | Structured agent-facing API |
| `Editor/LegacyEditor` | Document-native GraphView workflow editor |
| `Editor/GraphToolkit`, `Editor/Viewer` | Graph Toolkit editor integration and Run Viewer UI |
| `Editor/Pipeline`, `Editor/UnityAdapter` | Optional command transport and Unity-specific adapters |
| `Editor/Testing` | Test support (test-only assembly) |
| `Schemas~`, `Samples~`, `Editor/Templates~` | JSON schemas, sample workflows, templates (Unity-ignored folders) |
| `Tests` | Package test assemblies and vendored test-only plugin binaries |

## What changed in 0.1.5

Version 0.1.5 lets one workflow call another saved workflow, and corrects how missing inputs, Dry Run and resumed Runs behave:

- Added the `core.subworkflow` node. It calls another saved `.opweave.json` file of the project, one level deep. The inputs and outputs of that workflow become typed ports, and its steps follow the same permission, approval, Dry Run, cancellation and recovery rules as other steps. Both graph editors show and connect the ports.
- Workflow inputs that are left out now use their declared default. A Run with a missing required value is refused before anything changes in the project.
- Dry Run no longer refuses steps that open Prefab contents or work in them, or asset find, move and delete steps inside the allowed paths.
- A Run that goes on after a script reload or an Editor restart keeps the types of its workflow inputs.
- Corrected undo, live diagnostics and early loading in the Graph Toolkit editor, export through a linked folder, and the messages of refused Runs and of Setup Project.

**Before you upgrade from 0.1.4:** finish or cancel unfinished Runs, because they do not go on after the upgrade. Validate workflows again, because a plan hash from 0.1.4 is not accepted. Workflows with a missing required input can now be refused, and inputs that are left out now use their default, so a result can differ. No file needs a migration.

Test results, limitations and details are in [docs/releases/v0.1.5.md](docs/releases/v0.1.5.md).

## What changed in 0.1.4

Version 0.1.4 enables the document-native GraphView workflow editor on both exact supported Windows Unity Editors while preserving the existing Graph Toolkit lane on Unity 6000.5.11f1:

- Added persisted node layout positions, multi-document window isolation, Workflow Inputs/Outputs and `inputBindings` editing, and document-scoped Undo/Redo for admitted workflow edits.
- Preserved the shared save, validation, run-acceptance, approval, Registry, and JSON interoperability contracts; no new public API, Agent approval capability, file format, or implicit autosave was added.
- Completed the PERSIST-03 detailed design as a design ticket only. Editor-restart recovery for unsaved buffers remains unimplemented and outside v0.1.4.
- Verified on Windows 11 x64 with Unity 6000.0.67f1 and 6000.5.11f1.

Known limitations and deferred work remain documented in docs/releases/v0.1.4.md.

## What changed in 0.1.3

Version 0.1.3 strengthens recovery across Editor process boundaries:

- Compile recovery requires durable completion evidence before reporting completion; uncertain state moves to NeedsReview for a human decision.
- Recovery validates the captured environment before resuming and fails closed when it differs from the expected state.
- Verified on Windows 11 x64 with Unity 6000.0.67f1 and 6000.5.11f1. Graph Toolkit authoring is supported on the 6000.5 lane.

Known limitations and deferred work remain documented in docs/releases/v0.1.3.md.

## What changed in 0.1.2

Version 0.1.2 is a backwards-compatible patch release:

- Made canonical `.opweave.json` save locking safer across overlapping project roots by keying exclusion to the canonical resolved target path.
- Added bounded automatic retry for transient settings-write holds such as short-lived indexer or virus-scanner locks; persistent or externally changed content still fails closed.
- Corrected handling of destroyed Unity objects so fake-null references are treated as absent rather than live.
- Corrected folder creation after deletion of an asset at the same path; stale deleted-asset GUIDs no longer cause false collisions.
- Made prefab-unpack reconciliation safer by requiring verifiable recorded and live evidence before proving a step already applied or complete.
- Added explicit `OW-UNITY-002` diagnostics for malformed graph-carrier JSON instead of silently dropping undecodable carrier content.
- Improved Graph/JSON synchronization test isolation. This is internal test-infrastructure quality work, not a new public feature.
- Verified non-Graph-Toolkit package compatibility on Unity 6000.0.85f1. Graph Toolkit authoring remains Unity 6000.5+ only.

No existing public API, operation/type ID, plan hash, journal format, workflow format, or settings format intentionally changed in 0.1.2. Upgrading from 0.1.1 requires no migration. Users may notice `.opweave-locks` directories beside `.opweave.json` targets; they are intentional lock artifacts ignored by Unity import.

## What changed in 0.1.1

Version 0.1.1 is a backwards-compatible patch release:

- Added **Assets > Create > OpWeave > Graph** for creating `.opweavegraph` assets directly from the Unity Project Browser.
- Improved runner active-lock handoff so a run lock is retained until its exclusion is released.
- Corrected preflight handling for pending edge-fed inputs across scene, GameObject, transform, and prefab operations.
- Improved stability and regression-test integrity around domain reloads, interruption handling, registry publication, and recovery.
- Separated Unity 6000.5-gated Graph Toolkit tests into their own test assembly. This is test-infrastructure quality work, not a new public feature.

No existing public API, operation/type ID, plan hash, journal format, or settings format intentionally changed in 0.1.1.

## Version history

| Version | Status | Notes |
| --- | --- | --- |
| 0.1.5 | Current public release | Calling a saved workflow from another workflow, input defaults and early refusal of missing values, Dry Run and resume corrections |
| 0.1.4 | Previous public release | Document-native GraphView editor on both verified Editors, workflow I/O editing, persisted node layout, document-scoped Undo/Redo |
| 0.1.3 | Previous public release | Safer process-boundary recovery, fail-closed environment verification, dual-Editor acceptance |
| 0.1.2 | Previous public release | Safer JSON save locking, settings-write retry, destroyed-object and deleted-asset corrections, prefab-unpack evidence safety, malformed graph-carrier diagnostics, Unity 6000.0 compatibility verification |
| 0.1.1 | Previous public release | Project Browser graph creation, runner lock handoff fix, preflight pending-input fixes, stability and acceptance improvements |
| 0.1.0 | Previous public release | Initial Windows v1 public package transfer |

## License

OpWeave-authored code and documentation are licensed under the [Apache License, Version 2.0](LICENSE); see [NOTICE](NOTICE) and [LICENSING.md](LICENSING.md). Third-party components keep their own licenses — see [Third Party Notices](Packages/com.opweave.workflow/Third%20Party%20Notices.md), the test-plugin inventory `Packages/com.opweave.workflow/Tests/Plugins/THIRD_PARTY_NOTICES.txt`, and the license texts under `Tests/Plugins/Licenses/`.

## Known limitations

- **Windows-only.** macOS/Linux support is deferred past v1; running elsewhere is unsupported.
- **Editor-time only.** Runtime/players and in-game visual scripting are out of scope.
- **Sequential v1 execution.** Branching, loops, parallel execution, and reusable blueprint execution are outside the v1 execution contract. A workflow can call another workflow, but a called workflow cannot call a further one.
- **Operation list after startup.** The list can stay unavailable. This was seen when Unity stayed in the background after startup. Until it is ready, validation and Runs are refused. Opening an OpWeave window helped in some test runs and not in others.
- **Opening from the Project window.** A `.opweave.json` file can open in the script editor of Unity instead of the OpWeave editor. Use `Open...` in **Window > OpWeave > Workflow Editor**.
- **Human approval boundary.** Operations that require approval stop for a person; an agent cannot approve its own approval-requiring work.
- Initial scope targets Unity Editor editing operations; unrestricted execution of arbitrary C# is outside the v1 contract.

## Provenance

Version `0.1.5` corresponds to the tested Windows v1 development revision recorded in [VERSION](VERSION) and [release-lock.json](release-lock.json) (source: private `pippirium/OpWeave-dev`; the test results are in [docs/releases/v0.1.5.md](docs/releases/v0.1.5.md)). `0.1.5` identifies one immutable product payload; corrections ship under a later version, never by moving an existing tag.
