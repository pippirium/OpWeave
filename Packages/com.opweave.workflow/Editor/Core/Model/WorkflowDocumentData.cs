#nullable enable

using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace OpWeave.Core.Model
{
    /// <summary>
    /// The mutable input consumed by <see cref="WorkflowDocument.Create"/> (SPEC §A1).
    /// Members required by SPEC §A2 (<see cref="SchemaVersion"/>, <see cref="Id"/>,
    /// <see cref="Nodes"/>, <see cref="ControlEdges"/>) are nullable so their absence
    /// can be reported as OW-WF-003; every other member is optional and a null
    /// member means "not present" unless the member's explicit-null marker says it
    /// was written as the JSON literal <c>null</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="Extensions"/> holds the document's <c>x-*</c> extension properties as
    /// boundary <see cref="JToken"/>s (SPEC §0.4). Create accepts only keys starting
    /// with the <c>"x-"</c> prefix and converts each value to an immutable
    /// <see cref="JsonValue"/>; mutating the dictionary or its tokens afterwards never
    /// reaches the document.
    /// </remarks>
    public sealed class WorkflowDocumentData
    {
        public string? SchemaVersion { get; set; }
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public IList<string>? Tags { get; set; }
        public IList<WorkflowInput>? Inputs { get; set; }
        public IList<WorkflowOutput>? Outputs { get; set; }
        public IList<NodeData>? Nodes { get; set; }
        public IList<ControlEdge>? ControlEdges { get; set; }
        public IList<DataEdge>? DataEdges { get; set; }
        public IList<InputBinding>? InputBindings { get; set; }
        public LayoutInfo? Layout { get; set; }
        public IDictionary<string, JToken>? Extensions { get; set; }

        // SPEC §A2 member presence: the explicit-null markers the serializer
        // records for each P2 optional member. A non-null member value always
        // produces the Present state in the document; a null value produces
        // Null only when the matching marker is set and Absent otherwise, so
        // programmatic callers can express only absent vs present while the
        // reader preserves the explicit null it saw.
        internal MemberPresence TitlePresence { get; set; }
        internal MemberPresence DescriptionPresence { get; set; }
        internal MemberPresence TagsPresence { get; set; }
        internal MemberPresence InputsPresence { get; set; }
        internal MemberPresence OutputsPresence { get; set; }
        internal MemberPresence DataEdgesPresence { get; set; }
        internal MemberPresence InputBindingsPresence { get; set; }
        internal MemberPresence LayoutPresence { get; set; }
    }
}
