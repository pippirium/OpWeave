#nullable enable

using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Operations;
using OpWeave.Operations;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// local:T-W1.6-10:child-boundary — the <c>core.subworkflow</c> catalog row
    /// (SPEC §I.1, §D9 item 1) and its refusal to act as a runtime step.
    /// </summary>
    internal sealed class SubworkflowOperationTests
    {
        [Test]
        public void Descriptor_DeclaresOnlyTheConstantWorkflowPath()
        {
            var descriptor = new SubworkflowOperation().Descriptor;

            var port = descriptor.Inputs.Single();
            Assert.AreEqual("workflowPath", port.Name);
            Assert.AreEqual("unity.AssetPath", port.Type);
            Assert.IsTrue(port.Required);
            Assert.IsTrue(port.Constraints!.ConstantOnly);
            Assert.IsEmpty(descriptor.Outputs);
            Assert.IsEmpty(descriptor.SideEffects, "the child's steps carry their own effects");
        }

        [Test]
        public void RuntimeMembers_NeverReportSuccess()
        {
            var operation = new SubworkflowOperation();

            Assert.Throws<NotSupportedException>(() => operation.Preflight(null!));
            Assert.Throws<NotSupportedException>(() => operation.Execute(null!));
            Assert.IsInstanceOf<ReconcileResult.Unknown>(
                operation.Reconcile(null!, JsonValue.From(new JObject())));
        }
    }
}
