#nullable enable

using System;
using System.Collections.Generic;
using OpWeave.Core.Compiler;
using OpWeave.DocumentServices;
using Unity.GraphToolkit.Editor;
using UnityEngine;

namespace OpWeave.GraphToolkit
{
    /// <summary>
    /// The single node class every Operation maps to (SPEC §H6.2). The
    /// <see cref="operationId"/>/<see cref="version"/>/<see cref="nodeId"/>
    /// carrier lives in serialized node-class fields — Graph Toolkit node
    /// options expose no public value setter — set before
    /// <see cref="Graph.AddNode"/> when a graph is assembled from JSON
    /// (SPEC §H7.2). Custom Operations need no per-kind node class: the same
    /// class serves every Descriptor the Registry holds.
    /// </summary>
    /// <remarks>
    /// <see cref="OnDefinePorts"/> builds one fixed <see cref="OwControl"/>
    /// input <see cref="ControlInputName"/>, the inputs, control outputs
    /// (<c>"next"</c> in v1, SPEC appendix N) and outputs of the effective
    /// Descriptor, and a port for every other name the node stores
    /// (<see cref="OperationPort"/>). The effective Descriptor is the Registry's,
    /// or on <c>core.subworkflow</c> the one with the saved child's ports.
    /// The stored names are what keeps a constant or a wire alive while its
    /// port is not declared: before the first Registry snapshot, or when a child
    /// or an Operation changed. <see cref="GraphPortRefresh"/> keeps them current.
    /// </remarks>
    [Serializable]
    public sealed class OperationNode : Node
    {
        /// <summary>The fixed name of the single control input port.</summary>
        internal const string ControlInputName = "in";

        /// <summary>The registered Operation ID this node executes (SPEC §A4 grammar).</summary>
        [SerializeField] public string operationId = "";

        /// <summary>The registered Operation version.</summary>
        [SerializeField] public int version;

        /// <summary>The workflow node ID (SPEC §A4) this graph node represents.</summary>
        [SerializeField] public string nodeId = "";

        /// <summary>
        /// The §A1 node members the graph has no dedicated carrier for —
        /// <c>label</c> and <c>policy</c> — as one Canonical JSON object so a
        /// JSON → graph → JSON round-trip loses nothing (SPEC §H7); empty
        /// when the node carries neither.
        /// </summary>
        [SerializeField] public string extrasJson = "";

        /// <summary>
        /// The import token proving this element was created by the last
        /// <see cref="GraphJsonConverter.Import"/> (SPEC §0.6 SG-17
        /// provenance; see <see cref="OpWeaveGraph.importedTokens"/>); empty
        /// for a GUI-created node. Internal converter state — hand-editing
        /// it is unsupported.
        /// </summary>
        [SerializeField] internal string importToken = "";

        /// <summary>
        /// The document names of this node's data inputs, control outputs and
        /// data outputs at the last import or refresh. All are empty on an asset
        /// saved before they existed and on a node nobody refreshed yet.
        /// </summary>
        [SerializeField, HideInInspector] internal List<string> inputNames = new List<string>();

        /// <inheritdoc cref="inputNames"/>
        [SerializeField, HideInInspector] internal List<string> controlOutputNames = new List<string>();

        /// <inheritdoc cref="inputNames"/>
        [SerializeField, HideInInspector] internal List<string> outputNames = new List<string>();

        /// <summary>
        /// The saved child's ports at the last import or refresh. Null on every
        /// other Operation, and after a load, an undo or a reload until the
        /// next refresh.
        /// </summary>
        [NonSerialized] internal ChildPorts? childPorts;

        /// <summary>What the node says while its own policy has no effect (SPEC §D9).</summary>
        internal const string PolicyNote =
            "timeoutSeconds and maxAttempts on this node have no effect. " +
            "Set them on the steps inside the child workflow.";

        /// <summary><see cref="PolicyNote"/> in the width of a node header.</summary>
        internal const string PolicyNoteTitle = "Timeout and retries here have no effect";

        internal bool HasStoredNames =>
            inputNames.Count != 0 || controlOutputNames.Count != 0 || outputNames.Count != 0;

        /// <inheritdoc/>
        protected override void OnDefinePorts(IPortDefinitionContext context)
        {
            foreach (var port in OperationPort.Of(this, childPorts))
            {
                port.AddTo(context);
            }
            // The toolkit does not store these texts, so every definition sets them again.
            if (operationId == SubworkflowBoundary.OperationId &&
                GraphJsonConverter.HasPolicyValue(extrasJson))
            {
                Subtitle = PolicyNoteTitle;
                Tooltip = PolicyNote;
            }
            else if (Tooltip == PolicyNote)
            {
                Subtitle = null;
                Tooltip = null;
            }
        }
    }
}
