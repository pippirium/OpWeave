#nullable enable

// T-W5.3-28 [Edit] SPEC §D9 item 13: the typed child ports both graph editors
// show on a core.subworkflow node, taken from the saved child file.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpWeave.Core;
using OpWeave.Core.Model;
using OpWeave.Core.Operations;
using OpWeave.Core.Registry;
using OpWeave.Operations;
using OpWeave.UnityAdapter;
using OpWeave.UnityAdapter.Tests;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using Is = NUnit.Framework.Is;

namespace OpWeave.DocumentServices.Tests
{
    internal sealed class ChildPortsTests
    {
        private const string FixedPort = "in workflowPath: unity.AssetPath required";

        private static readonly string[] s_childPorts =
        {
            FixedPort,
            "in word: core.String required",
            "in flag: core.Bool required",
            "in count: core.Int required",
            "out said: core.String",
        };

        private RunnerHostFixture _fixture = null!;
        private SavedChildScenario _child = null!;

        [SetUp]
        public void SetUp()
        {
            _fixture = new RunnerHostFixture(Path.GetFullPath(Path.Combine(
                Application.dataPath, "../Temp/OpWeaveChildPorts")));
            _fixture.Register(new StartOperation(), 'a');
            _child = new SavedChildScenario(_fixture);
        }

        [TearDown]
        public void TearDown()
        {
            _child.Dispose();
            _fixture.Dispose();
        }

        private static JObject Sub(JObject parent) => (JObject)parent["nodes"]![2]!;

        private static WorkflowDocument Read(JObject workflow)
        {
            var read = WorkflowSerializer.Read(workflow.ToString());
            Assert.IsTrue(read.Ok, string.Join("; ", read.Diagnostics));
            return read.Value!;
        }

        private static string[] Describe(ChildPorts ports)
        {
            string Port(PortDescriptor port) =>
                $"{port.Name}: {port.Type}" +
                (port.Required ? " required" : "") +
                (port.Default is null ? "" : " = " + port.Default.CanonicalText);
            return ports.Descriptor.Inputs.Select(port => "in " + Port(port))
                .Concat(ports.Descriptor.Outputs.Select(port => "out " + Port(port)))
                .ToArray();
        }

        private void AssertPorts(
            RegistrySnapshot snapshot, bool childResolved, string[] expected, string because = "")
        {
            var ports = ChildPorts.Resolve(Read(_child.Parent()), snapshot).Single();

            Assert.AreEqual("sub", ports.Key.Id, because);
            Assert.That(Describe(ports.Value), Is.EqualTo(expected), because);
            Assert.AreEqual(childResolved, ports.Value.ChildResolved, because);
        }

        // ── What a valid child shows ─────────────────────────────────────────

        [Test]
        public void ValidChild_ShowsTypeRequiredAndDefaultOfEveryPort()
        {
            var snapshot = _fixture.Snapshot();
            AssertPorts(snapshot, true, s_childPorts);

            var child = SavedChildScenario.Child();
            child["inputs"]![2]!["required"] = false;
            child["inputs"]![2]!["default"] = 7;
            _child.SaveChild(child.ToString());

            AssertPorts(snapshot, true, new[]
            {
                FixedPort,
                "in word: core.String required",
                "in flag: core.Bool required",
                "in count: core.Int = 7",
                "out said: core.String",
            });
        }

        // unity.component.add declares a Component; the constant componentType
        // inside the child makes it an Animator.
        [Test]
        public void ChildOutput_ShowsItsRefinedType()
        {
            _fixture.Register(new ComponentAddOperation(), 'f');
            _child.SaveChild(@"{'schemaVersion':'1.0','id':'example.child',
                'inputs':[{'id':'target','type':'unity.GameObjectRef','required':true}],
                'outputs':[{'id':'animator','from':{'node':'add','port':'component'}}],
                'nodes':[{'id':'start','operation':'core.start','version':1},
                    {'id':'add','operation':'unity.component.add','version':1,
                        'parameters':{'componentType':'UnityEngine.Animator'}}],
                'controlEdges':[{'from':'start','to':'add'}],
                'inputBindings':[{'fromInput':'target','to':{'node':'add','port':'target'}}]}"
                .Replace('\'', '"'));

            AssertPorts(_fixture.Snapshot(), true, new[]
            {
                FixedPort,
                "in target: unity.GameObjectRef required",
                "out animator: unity.ComponentRef<unity.Animator>",
            });
        }

        [Test]
        public void EveryNodeOfTheDocument_HasThePortsOfItsOwnPath()
        {
            var parent = _child.Parent();
            var nodes = (JArray)parent["nodes"]!;
            JObject Copy(string id)
            {
                var copy = (JObject)Sub(parent).DeepClone();
                copy["id"] = id;
                nodes.Add(copy);
                return copy;
            }
            Copy("again");
            Copy("elsewhere")["parameters"]!["workflowPath"] = "Assets/Elsewhere.opweave.json";
            ((JObject)Copy("pathless")["parameters"]!).Remove("workflowPath");
            // A node somebody just duplicated in an editor still has the id of its source.
            Copy("sub")["parameters"]!["workflowPath"] = "Assets/Elsewhere.opweave.json";
            Copy("unregistered")["version"] = 2;
            var document = Read(parent);

            var ports = ChildPorts.Resolve(document, _fixture.Snapshot());

            var subs = document.Nodes.Where(node => node.Operation == "core.subworkflow").ToList();
            Assert.That(ports.Keys, Is.EquivalentTo(subs.Take(5)));
            foreach (var node in subs.Take(2))
            {
                Assert.That(Describe(ports[node]), Is.EqualTo(s_childPorts), node.Id);
            }
            foreach (var node in subs.Skip(2).Take(3))
            {
                Assert.That(Describe(ports[node]), Is.EqualTo(new[] { FixedPort }), node.Id);
                Assert.IsFalse(ports[node].ChildResolved, node.Id);
            }
        }

        // ── A child that cannot be used ──────────────────────────────────────

        [TestCase("not JSON", "{", "")]
        [TestCase("nested", "test.saved.echo", "core.subworkflow")]
        [TestCase("reserved input name", "\"word\"", "\"workflowPath\"")]
        [TestCase("unknown Operation", "test.saved.echo", "test.saved.unknown")]
        [TestCase("unknown port", "\"port\": \"text\"", "\"port\": \"none\"")]
        public void UnusableChild_LeavesTheFixedPort_UntilItIsRepaired(
            string reason, string text, string replacement)
        {
            var snapshot = _fixture.Snapshot();
            var usable = SavedChildScenario.Child().ToString();
            StringAssert.Contains(text, usable);

            _child.SaveChild(usable.Replace(text, replacement));
            AssertPorts(snapshot, false, new[] { FixedPort }, reason);
            AssertPorts(snapshot, false, new[] { FixedPort }, reason + ", asked again");

            _child.SaveChild(usable);
            AssertPorts(snapshot, true, s_childPorts, reason + ", repaired");
        }

        [Test]
        public void MissingOrUnreadableChild_LeavesTheFixedPort_UntilItCanBeRead()
        {
            var snapshot = _fixture.Snapshot();
            AssertPorts(snapshot, true, s_childPorts);

            using (new FileStream(
                _child.ChildFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                AssertPorts(snapshot, false, new[] { FixedPort }, "held by another program");
            }
            AssertPorts(snapshot, true, s_childPorts, "readable again");

            _child.DeleteChild();
            AssertPorts(snapshot, false, new[] { FixedPort }, "deleted");

            _child.SaveChild(SavedChildScenario.Child().ToString());
            AssertPorts(snapshot, true, s_childPorts, "restored");
        }

        // ── Following the saved file and the Registry ────────────────────────

        // A version control checkout can keep the length and the time stamp.
        [Test]
        public void ChangedText_ChangesThePorts_EvenWithTheSameLengthAndTime()
        {
            var snapshot = _fixture.Snapshot();
            var saved = File.GetLastWriteTimeUtc(_child.ChildFile);
            AssertPorts(snapshot, true, s_childPorts);

            _child.SaveChild(
                SavedChildScenario.Child().ToString().Replace("\"word\"", "\"term\""));
            File.SetLastWriteTimeUtc(_child.ChildFile, saved);

            AssertPorts(
                snapshot, true,
                s_childPorts.Select(port => port.Replace("word", "term")).ToArray());
        }

        [Test]
        public void UnchangedChild_IsCheckedOncePerSnapshot_WhateverUsesIt()
        {
            var step = new CountedOperation();
            _fixture.Register(step, 'f');
            _child.SaveChild(SavedChildScenario.Child().ToString()
                .Replace("test.saved.echo", CountedOperation.Id));
            var two = _child.Parent();
            var second = (JObject)Sub(two).DeepClone();
            second["id"] = "again";
            ((JArray)two["nodes"]!).Add(second);

            var snapshot = _fixture.Snapshot();
            AssertPorts(snapshot, true, s_childPorts);
            Assert.AreEqual(1, step.Checks, "the first use checks the child");

            Assert.AreEqual(2, ChildPorts.Resolve(Read(two), snapshot).Count);
            AssertPorts(snapshot, true, s_childPorts);
            Assert.AreEqual(1, step.Checks, "the text and the Registry are the same");

            AssertPorts(_fixture.Snapshot(), true, s_childPorts);
            Assert.AreEqual(2, step.Checks, "another snapshot may judge it differently");
        }

        [Test]
        public void ChangedRegistry_ChangesThePorts_OfAnUnchangedChild()
        {
            _child.SaveChild(SavedChildScenario.Child().ToString()
                .Replace("test.saved.echo", CountedOperation.Id));
            var before = _fixture.Snapshot();
            AssertPorts(before, false, new[] { FixedPort });

            _fixture.Register(new CountedOperation(), 'f');

            AssertPorts(_fixture.Snapshot(), true, s_childPorts);
            AssertPorts(before, false, new[] { FixedPort });
        }

        // unity.script.create judges its path by the codePaths setting, so the same
        // child can be valid under one settings file and not under another.
        [Test]
        public void ChangedSettings_ChangeThePorts_OfAnUnchangedChild()
        {
            _fixture.Register(new CreateScriptOperation(), 'f');
            _child.SaveChild(@"{'schemaVersion':'1.0','id':'example.child',
                'inputs':[{'id':'replace','type':'core.Bool','required':true}],
                'nodes':[{'id':'start','operation':'core.start','version':1},
                    {'id':'write','operation':'unity.script.create','version':1,
                        'parameters':{'path':'Assets/Tools/Made.cs','content':'class Made {}'}}],
                'controlEdges':[{'from':'start','to':'write'}],
                'inputBindings':[{'fromInput':'replace','to':{'node':'write','port':'overwrite'}}]}"
                .Replace('\'', '"'));
            var ports = new[] { FixedPort, "in replace: core.Bool required" };
            var snapshot = _fixture.Snapshot();
            var file = Path.Combine(
                RunnerHostFixture.ProjectRoot, OpWeaveSettingsLoader.DefaultFilePath);
            var prior = File.Exists(file) ? File.ReadAllBytes(file) : null;
            void AllowTools() =>
                File.WriteAllText(file, "{\"version\":2,\"codePaths\":[\"Assets/Tools/\"]}");
            try
            {
                File.Delete(file);
                AssertPorts(snapshot, false, new[] { FixedPort }, "only Assets/Scripts/ by default");
                AllowTools();
                AssertPorts(snapshot, true, ports, "the path is allowed");
                using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    AssertPorts(snapshot, false, new[] { FixedPort }, "unreadable settings allow nothing");
                }
                AssertPorts(snapshot, true, ports, "readable again");
                File.Delete(file);
                AssertPorts(snapshot, false, new[] { FixedPort }, "the default again");
            }
            finally
            {
                File.Delete(file);
                if (prior is not null)
                {
                    File.WriteAllBytes(file, prior);
                }
            }
        }

        // ── Documents and moments without child ports ────────────────────────

        [Test]
        public void DocumentWithoutSubworkflow_CostsNothing()
        {
            var snapshot = _fixture.Snapshot();
            var parent = Read(_child.Parent());
            var ordinary = Read(SavedChildScenario.Child());
            Assert.IsEmpty(ChildPorts.Resolve(ordinary, snapshot));
            ChildPorts.Resolve(parent, snapshot);

            Assert.That(
                () => { ChildPorts.Resolve(ordinary, snapshot); }, Is.Not.AllocatingGCMemory());
            Assert.That(
                () => { ChildPorts.Resolve(parent, snapshot); },
                UnityEngine.TestTools.Constraints.Is.AllocatingGCMemory(),
                "the measurement sees a resolved child");
        }

        [Test]
        public void WithoutASnapshot_NoNodeHasChildPorts()
        {
            Assert.IsEmpty(ChildPorts.Resolve(Read(_child.Parent()), null));

            AssertPorts(_fixture.Snapshot(), true, s_childPorts);
            Assert.IsEmpty(ChildPorts.Resolve(Read(_child.Parent()), null));
        }

        /// <summary>The ports of the echo step, counting how often it is checked.</summary>
        private sealed class CountedOperation : OperationBase
        {
            internal const string Id = "test.ports.counted";

            internal int Checks { get; private set; }

            public override OperationDescriptor Descriptor { get; } =
                Op.Define(Id, 1)
                    .Summary("Counts how often the compiler checks it.")
                    .Input("text", "core.String", required: true)
                    .Input("flag", "core.Bool", required: false)
                    .Input("count", "core.Int", required: false)
                    .Output("text", "core.String")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();

            public override IReadOnlyList<Diagnostic> ValidateStatic(StaticContext ctx)
            {
                Checks++;
                return Array.Empty<Diagnostic>();
            }

            public override StepResult Execute(StepContext ctx) =>
                throw new NotSupportedException();
        }
    }
}
