#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using OpWeave.Core;
using OpWeave.Core.Operations;
using OpWeave.Operations;

namespace OpWeave.UnityAdapter.Tests
{
    /// <summary>
    /// One saved child workflow and a parent that connects to it in every way a
    /// document can: a constant, a data edge and an input binding into the child,
    /// and a data edge and a workflow output out of it. The tests of both graph
    /// editors share it.
    /// </summary>
    internal sealed class SavedChildScenario : IDisposable
    {
        private readonly string _folder =
            "Assets/OpWeaveSavedChild_" + Guid.NewGuid().ToString("N").Substring(0, 8);

        internal SavedChildScenario(RunnerHostFixture fixture)
        {
            fixture.Register(new SubworkflowOperation(), 'b');
            fixture.Register(new EchoOperation(Ran), 'd');
            Directory.CreateDirectory(FullFolder);
            SaveChild(Child().ToString());
        }

        private string FullFolder => Path.Combine(RunnerHostFixture.ProjectRoot, _folder);

        /// <summary>The full path of the child file.</summary>
        internal string ChildFile => Path.Combine(FullFolder, "Child.opweave.json");

        /// <summary>What each executed step received, in order.</summary>
        internal List<string> Ran { get; } = new List<string>();

        /// <summary>What a Run of <see cref="Parent"/> leaves in <see cref="Ran"/>.</summary>
        internal static readonly string[] ExpectedRun =
        {
            "mine False 0", "from the parent input True 3", "echo of from the parent input False 0",
        };

        /// <summary>A fresh copy of the child document as first saved.</summary>
        internal static JObject Child() => JObject.Parse(
            @"{'schemaVersion':'1.0','id':'example.child',
            'inputs':[{'id':'word','type':'core.String','required':true},
                {'id':'flag','type':'core.Bool','required':true},
                {'id':'count','type':'core.Int','required':true}],
            'outputs':[{'id':'said','from':{'node':'step','port':'text'}}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'step','operation':'test.saved.echo','version':1}],
            'controlEdges':[{'from':'start','to':'step'}],
            'inputBindings':[{'fromInput':'word','to':{'node':'step','port':'text'}},
                {'fromInput':'flag','to':{'node':'step','port':'flag'}},
                {'fromInput':'count','to':{'node':'step','port':'count'}}]}");

        /// <summary>A fresh copy of the parent document.</summary>
        internal JObject Parent() => JObject.Parse(
            @"{'schemaVersion':'1.0','id':'example.parent',
            'inputs':[{'id':'who','type':'core.String','required':false,
                'default':'from the parent input'}],
            'outputs':[{'id':'heard','from':{'node':'sub','port':'said'}}],
            'nodes':[{'id':'start','operation':'core.start','version':1},
                {'id':'before','operation':'test.saved.echo','version':1,
                    'parameters':{'text':'mine'}},
                {'id':'sub','operation':'core.subworkflow','version':1,
                    'parameters':{'workflowPath':'" + _folder + @"/Child.opweave.json','count':3}},
                {'id':'after','operation':'test.saved.echo','version':1}],
            'controlEdges':[{'from':'start','to':'before'},{'from':'before','to':'sub'},
                {'from':'sub','to':'after'}],
            'dataEdges':[{'from':{'node':'before','port':'flag'},'to':{'node':'sub','port':'flag'}},
                {'from':{'node':'sub','port':'said'},'to':{'node':'after','port':'text'}}],
            'inputBindings':[{'fromInput':'who','to':{'node':'sub','port':'word'}}]}");

        /// <summary>Saves <paramref name="text"/> as the child, whatever it is.</summary>
        internal void SaveChild(string text) => File.WriteAllText(ChildFile, text);

        internal void DeleteChild() => File.Delete(ChildFile);

        public void Dispose()
        {
            Directory.Delete(FullFolder, recursive: true);
            File.Delete(FullFolder + ".meta");
        }

        private sealed class EchoOperation : OperationBase
        {
            private readonly List<string> _ran;

            internal EchoOperation(List<string> ran)
            {
                _ran = ran;
            }

            public override OperationDescriptor Descriptor { get; } =
                Op.Define("test.saved.echo", 1)
                    .Summary("Records what it receives and answers it.")
                    .Input("text", "core.String", required: true)
                    .Input("flag", "core.Bool", required: false)
                    .Input("count", "core.Int", required: false)
                    .Output("text", "core.String")
                    .Output("flag", "core.Bool")
                    .Effects(EffectNames.Read)
                    .Idempotency(Idempotency.Idempotent)
                    .Build();

            public override PreflightResult Preflight(StepContext ctx) =>
                new PreflightResult(
                    Array.Empty<Diagnostic>(), Array.Empty<PlannedChange>(),
                    RunnerHostFixture.Json("{}"));

            public override StepResult Execute(StepContext ctx)
            {
                var text = ctx.Get<string>("text");
                _ran.Add(text +
                    " " + (ctx.IsPresent("flag") && ctx.Get<bool>("flag")) +
                    " " + (ctx.IsPresent("count") ? ctx.Get<int>("count") : 0));
                ctx.SetOutput("text", "echo of " + text);
                ctx.SetOutput("flag", true);
                return StepResult.Succeeded();
            }
        }
    }
}
