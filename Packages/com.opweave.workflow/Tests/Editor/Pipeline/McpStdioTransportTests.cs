#nullable enable
// T-W3.8-03 [Edit] tests — local:T-W3.8-03:mcp-transport-smoke-67 —
// the `unity mcp` stdio transport exercised end to end through the
// real external CLI against THIS running Editor: JSON-RPC initialize
// handshake, tools/list, a representative read and a representative
// mutation tools/call, malformed/transport-failure handling, and
// shutdown/cleanup — plus root/session binding (the MCP answers the
// same Registry generation the CLI reports) and redaction (the
// descriptor's evalToken never crosses the stdio stream).
//
// The harness is a minimal newline-delimited-JSON-RPC client kept
// inside the test assembly — no external MCP dependency. Each
// redirected stream has exactly ONE reader — a StdioLinePump task
// feeding a queue the coroutine drains while it pumps Editor frames —
// so no overlapping ReadLineAsync can strand a pending read and stderr
// can never fill its pipe buffer and deadlock the child. Every read
// pumps Editor frames so a spawned `unity mcp` cannot starve the
// pipeline server it connects to.
using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using static OpWeave.Pipeline.Tests.CliTransport;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// <c>local:T-W3.8-03:mcp-transport-smoke-67</c> — stdio MCP
    /// initialize / tools.list / tools.call / malformed / shutdown
    /// coverage through the spawned <c>unity mcp</c> server.
    /// </summary>
    internal sealed class McpStdioTransportTests
    {
        private const double McpReadDeadlineSec = 60.0;
        private const double McpExitDeadlineSec = 30.0;

        private sealed class McpSession
        {
            internal Process Process = null!;
            internal StdioLinePump Stdout = null!;
            internal StdioLinePump Stderr = null!;
            internal readonly StringBuilder StdoutLog = new();
            internal readonly StringBuilder StderrLog = new();
            internal int NextId = 1;
            // A stdin write that hit a closed/broken pipe — the
            // server's own fail-closed answer to malformed input,
            // recorded by WriteRawLine instead of thrown through the
            // coroutine.
            internal bool StdinBroken;

            internal static McpSession Start()
            {
                var cli = FindUnityCli();
                var psi = new ProcessStartInfo(cli)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                };
                psi.StandardOutputEncoding = s_utf8;
                psi.StandardErrorEncoding = s_utf8;
                psi.Environment["UNITY_NON_INTERACTIVE"] = "1";
                psi.ArgumentList.Add("mcp");
                psi.ArgumentList.Add("--project-path");
                psi.ArgumentList.Add(ProjectRoot);
                psi.ArgumentList.Add("--format");
                psi.ArgumentList.Add("json");
                var process = Process.Start(psi)!;
                return new McpSession
                {
                    Process = process,
                    Stdout = new StdioLinePump(process.StandardOutput),
                    Stderr = new StdioLinePump(process.StandardError),
                };
            }

            // Every stdin write routes here: a server that closed the
            // transport makes the write throw, and that closure IS a
            // fail-closed answer the caller may accept — so it is
            // recorded on StdinBroken, never thrown through the
            // coroutine where it would fail the test before the
            // accepted path ran.
            internal void WriteRawLine(string line)
            {
                if (StdinBroken)
                {
                    return;
                }
                try
                {
                    Process.StandardInput.WriteLine(line);
                    Process.StandardInput.Flush();
                }
                catch (Exception)
                {
                    StdinBroken = true;
                }
            }

            // One JSON-RPC request → its response object. Lines that
            // are not objects or carry a different id (notifications,
            // server-initiated messages, stray banner text) are
            // consumed and preserved in StdoutLog — the redaction
            // check below audits every byte the server emitted.
            internal IEnumerator Request(
                string method, JObject? parameters, JObject? response)
            {
                var id = NextId++;
                var request = new JObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = method,
                };
                if (parameters is not null)
                {
                    request["params"] = parameters;
                }
                WriteRawLine(request.ToString(
                    Newtonsoft.Json.Formatting.None));

                var deadline =
                    EditorApplication.timeSinceStartup +
                    McpReadDeadlineSec;
                while (EditorApplication.timeSinceStartup < deadline)
                {
                    while (Stdout.TryDequeue(out var text))
                    {
                        StdoutLog.AppendLine(text);
                        JObject? message = null;
                        try { message = JObject.Parse(text!); }
                        catch (Exception) { message = null; }
                        if (message is not null &&
                            message["id"]?.Value<int>() == id)
                        {
                            // The caller's object receives the matched
                            // reply's own properties — a JObject can
                            // only hold JProperty children, so the
                            // message itself is never a valid child
                            // content (ReplaceAll(message) throws
                            // "Can not add JObject to JObject" — the
                            // w3803-67-r3 ArgumentException).
                            response?.ReplaceAll(message.Properties());
                            yield break;
                        }
                    }
                    // The stream ended (the child exited or closed it)
                    // and every line it wrote is consumed — no
                    // response can still arrive.
                    if (Stdout.Drained)
                    {
                        yield break;
                    }
                    yield return null;
                }
            }

            internal void Notify(string method) =>
                WriteRawLine(new JObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = method,
                }.ToString(Newtonsoft.Json.Formatting.None));

            // Move every queued-but-unconsumed line on both streams
            // into the capture logs — the shutdown drain makes the
            // redaction audit cover trailing stdout and the whole
            // stderr stream, not only the lines a Request consumed.
            internal void FlushCaptures()
            {
                while (Stdout.TryDequeue(out var line))
                {
                    StdoutLog.AppendLine(line);
                }
                while (Stderr.TryDequeue(out var line))
                {
                    StderrLog.AppendLine(line);
                }
            }

            // The bounded post-exit drain: the readers reach EOF once
            // the child is gone, then the queued tail moves into the
            // logs. The deadline keeps a wedged pipe from hanging the
            // fixture — an incomplete drain is recorded on the
            // evidence row, never hidden.
            internal IEnumerator DrainCaptures()
            {
                var deadline =
                    EditorApplication.timeSinceStartup + 10.0;
                while (EditorApplication.timeSinceStartup < deadline)
                {
                    FlushCaptures();
                    if (Stdout.Drained && Stderr.Drained)
                    {
                        yield break;
                    }
                    yield return null;
                }
                FlushCaptures();
            }
        }

        // The live MCP session, kept on the fixture so a failed test
        // still gets its child reaped — a coroutine cannot yield
        // inside finally, so the unconditional kill rides the
        // teardown instead of a try/finally in the test body.
        private McpSession? m_session;

        [UnitySetUp]
        public IEnumerator UnitySetUp()
        {
            LogAssert.ignoreFailingMessages = true;
            yield return WaitAgentServiceReady();
        }

        [UnityTearDown]
        public IEnumerator UnityTearDown()
        {
            if (m_session is not null)
            {
                try
                {
                    if (!m_session.Process.HasExited)
                    {
                        m_session.Process.Kill();
                    }
                    m_session.Process.WaitForExit(15000);
                }
                catch (Exception) { /* already gone */ }
                // A teardown that arrives before the test's own drain
                // still collects what the pumps captured — bounded by
                // the dead child's EOF, not the Editor clock.
                try
                {
                    m_session.Stdout.Reader.Wait(2000);
                    m_session.Stderr.Reader.Wait(2000);
                }
                catch (Exception) { /* a reader fault is captured */ }
                m_session.FlushCaptures();
                m_session.Process.Dispose();
                m_session = null;
            }
            LogAssert.ignoreFailingMessages = false;
            yield break;
        }

        // Full stdio lifecycle: initialize → initialized → tools/list →
        // read call → mutation call → malformed input → exit. The
        // process must terminate (gracefully or killed as a recorded
        // finding); no child is ever left running.
        [UnityTest]
        [Timeout(600000)]
        public IEnumerator McpStdio_FullLifecycle_ViaUnityMcp()
        {
            var evidence = new CliEvidence();
            _ = FindUnityCli();

            m_session = McpSession.Start();
            var session = m_session;
            var exitObserved = false;
            var exitNote = "";
            {
                Assert.That(session.Process.HasExited, Is.False,
                    "the `unity mcp` process exited before the " +
                    "handshake");

                // ── initialize handshake.
                var init = new JObject();
                yield return session.Request(
                    "initialize",
                    new JObject
                    {
                        ["protocolVersion"] = "2025-06-18",
                        ["capabilities"] = new JObject(),
                        ["clientInfo"] = new JObject
                        {
                            ["name"] = "opweave-mcp-probe",
                            ["version"] = "1.0",
                        },
                    },
                    init);
                Assert.That(init.HasValues, Is.True,
                    "the MCP server did not answer initialize — " +
                    session.StdoutLog.ToString());
                var initResult = init["result"] as JObject;
                Assert.That(init["error"], Is.Null,
                    "initialize returned an error: " +
                    init.ToString(Newtonsoft.Json.Formatting.None));
                Assert.That(initResult, Is.Not.Null,
                    "initialize must return a result");
                Assert.That(
                    initResult!["serverInfo"]?["name"]?.ToString(),
                    Is.Not.Null.And.Not.Empty,
                    "initialize must name the server");
                evidence.Add(
                    "mcp", "initialize", "pass",
                    "server " +
                    initResult!["serverInfo"]?["name"]?.ToString() +
                    " protocol " +
                    initResult["protocolVersion"]?.ToString());
                session.Notify("notifications/initialized");

                // ── tools/list: every §H1 command surfaces as an
                // opweave_* tool.
                var listed = new JObject();
                yield return session.Request(
                    "tools/list", null, listed);
                Assert.That(listed["error"], Is.Null,
                    "tools/list returned an error: " +
                    listed.ToString(Newtonsoft.Json.Formatting.None));
                var tools =
                    (listed["result"] as JObject)?["tools"] as JArray;
                Assert.That(tools, Is.Not.Null.And.Not.Empty,
                    "tools/list returned no tools");
                foreach (var command in s_expectedCommands)
                {
                    Assert.That(
                        tools!.Any(
                            t => (string?)t["name"] ==
                                "opweave_" + command),
                        Is.True,
                        "tools/list must expose opweave_" + command);
                }
                evidence.Add(
                    "mcp", "tools/list", "pass",
                    tools!.Count + " tools; all 14 opweave_* present");

                // ── binding proof: the read tool answers the same
                // Registry generation the CLI reports — MCP is bound
                // to THIS Editor session, not a sibling project.
                var registryCli = new CliResult();
                yield return RunCliReadOnly(
                    registryCli, CliCallTimeoutMs,
                    "opweave", "get_registry_status");
                var cliGeneration = (string?)AgentData(
                    CliJson(registryCli, "get_registry_status"))
                    ["generationId"];

                var call = new JObject();
                yield return session.Request(
                    "tools/call",
                    new JObject
                    {
                        ["name"] = "opweave_get_registry_status",
                        ["arguments"] = new JObject(),
                    },
                    call);
                Assert.That(call["error"], Is.Null,
                    "tools/call get_registry_status errored: " +
                    call.ToString(Newtonsoft.Json.Formatting.None));
                var callData = ToolCallData(call);
                Assert.That(
                    callData is not null &&
                    callData["ok"]?.Value<bool>() == true,
                    Is.True,
                    "the MCP read call must answer an ok envelope — " +
                    call.ToString(Newtonsoft.Json.Formatting.None));
                var mcpGeneration =
                    (string?)(callData!["data"] as JObject)
                        ?["generationId"];
                Assert.That(mcpGeneration,
                    Is.EqualTo(cliGeneration),
                    "the MCP session must be bound to this Editor's " +
                    "Registry (CLI " + cliGeneration + " vs MCP " +
                    mcpGeneration + ")");
                evidence.Add(
                    "mcp", "tools/call opweave_get_registry_status",
                    "pass",
                    "generationId " + mcpGeneration +
                    " matches the CLI answer — same session");

                // ── mutation leg: execute_workflow through MCP admits
                // a Run — a write-path tool call, not a read.
                var probeName =
                    "OpWeaveMcpProbe" + Guid.NewGuid().ToString("N");
                var probe = new GameObject(probeName);
                try
                {
                    var workflow =
                        "{\"schemaVersion\":\"1.0\"," +
                        "\"id\":\"example.mcp-smoke-find\"," +
                        "\"nodes\":[" +
                        "{\"id\":\"start\",\"operation\":\"core.start\"," +
                        "\"version\":1}," +
                        "{\"id\":\"find\"," +
                        "\"operation\":\"unity.gameobject.find\"," +
                        "\"version\":1," +
                        "\"parameters\":{\"name\":\"" + probeName +
                        "\"}}]," +
                        "\"controlEdges\":[" +
                        "{\"from\":\"start\",\"fromPort\":\"next\"," +
                        "\"to\":\"find\"}]}";
                    var mutate = new JObject();
                    yield return session.Request(
                        "tools/call",
                        new JObject
                        {
                            ["name"] = "opweave_execute_workflow",
                            ["arguments"] = new JObject
                            {
                                ["workflow"] = JObject.Parse(workflow),
                            },
                        },
                        mutate);
                    Assert.That(mutate["error"], Is.Null,
                        "tools/call execute_workflow errored: " +
                        mutate.ToString(
                            Newtonsoft.Json.Formatting.None));
                    var mutateData = ToolCallData(mutate);
                    Assert.That(
                        mutateData is not null &&
                        mutateData["ok"]?.Value<bool>() == true &&
                        !string.IsNullOrEmpty(
                            (string?)(
                                mutateData["data"] as JObject)
                                ?["runId"]),
                        Is.True,
                        "the MCP mutation call must admit a Run — " +
                        mutate.ToString(
                            Newtonsoft.Json.Formatting.None));
                    var runId = (string?)(
                        mutateData!["data"] as JObject)!["runId"];
                    evidence.Add(
                        "mcp", "tools/call opweave_execute_workflow",
                        "pass", "admitted run " + runId);

                    var runBox = new RunStateBox();
                    yield return PollRunToDecided(runBox, runId!);
                    Assert.That(runBox.State, Is.EqualTo("succeeded"),
                        "the MCP-admitted Run must succeed — final " +
                        "state " + runBox.State);
                }
                finally
                {
                    if (probe is not null)
                    {
                        UnityEngine.Object.DestroyImmediate(probe);
                    }
                }

                // ── malformed input: an unparseable line and a call
                // to a nonexistent tool must fail closed — an error
                // response, an isError/ok:false result or a closed
                // transport, never a success. The writes ride the
                // tolerant path so a server that shuts the pipe after
                // the garbage line is itself the accepted evidence —
                // a write-side IOException can never fail the test
                // ahead of the accepted branch.
                session.WriteRawLine("{not json");
                var bogus = new JObject();
                yield return session.Request(
                    "tools/call",
                    new JObject
                    {
                        ["name"] = "opweave_no_such_tool",
                        ["arguments"] = new JObject(),
                    },
                    bogus);
                if (session.Process.HasExited || session.StdinBroken)
                {
                    // Closing the transport on garbage — or breaking
                    // the client's write to it — is a fail-closed
                    // answer too: recorded, not punished.
                    evidence.Add(
                        "mcp", "malformed input", "pass",
                        session.Process.HasExited
                            ? "server closed the transport after " +
                              "malformed input"
                            : "the stdin write failed — the server " +
                              "shut the transport after malformed " +
                              "input");
                }
                else if (bogus.HasValues &&
                         bogus["error"] is not null)
                {
                    evidence.Add(
                        "mcp", "malformed input", "pass",
                        "JSON-RPC error " +
                        bogus["error"]!["code"]?.ToString());
                }
                else if (bogus.HasValues)
                {
                    var bogusResult = bogus["result"] as JObject;
                    Assert.That(
                        bogusResult?["isError"]?.Value<bool>() ??
                        (bogusResult?["structuredContent"]?["ok"]
                            ?.Value<bool>() == false),
                        Is.True,
                        "a call to a nonexistent tool must answer an " +
                        "error or isError result — " +
                        bogus.ToString(
                            Newtonsoft.Json.Formatting.None));
                    evidence.Add(
                        "mcp", "malformed input", "pass",
                        "tool-not-found answered as an error result");
                }
                else if (CapturedErrorReply(session))
                {
                    // The parse-error reply to the garbage line carries
                    // no matching id (JSON-RPC answers id:null there),
                    // so Request() never claims it — it sits in the
                    // captured stdout. An error object there is the
                    // same fail-closed answer the bogus-call error is.
                    evidence.Add(
                        "mcp", "malformed input", "pass",
                        "an id-less JSON-RPC error reply was captured " +
                        "on stdout after malformed input");
                }
                else
                {
                    evidence.Add(
                        "mcp", "malformed input", "fail",
                        "no response and transport still open after " +
                        "malformed input");
                    Assert.Fail(
                        "the MCP server neither answered nor closed " +
                        "after malformed input");
                }
            }

            // ── shutdown/cleanup: the standard exit notification,
            // then stdin EOF; whichever the server honours, the
            // process must be gone inside the deadline or be killed —
            // no orphan survives the fixture. Sequential code, not a
            // finally: a coroutine cannot yield inside finally, and a
            // mid-test failure still reaps the child in the teardown.
            {
                if (!session.Process.HasExited)
                {
                    session.Notify("notifications/exit");
                }
                var exitDeadline =
                    EditorApplication.timeSinceStartup +
                    McpExitDeadlineSec;
                var stdinClosed = false;
                while (!session.Process.HasExited &&
                       EditorApplication.timeSinceStartup < exitDeadline)
                {
                    if (!stdinClosed &&
                        EditorApplication.timeSinceStartup >
                            exitDeadline - McpExitDeadlineSec + 15.0)
                    {
                        try { session.Process.StandardInput.Close(); }
                        catch (Exception) { /* already closed */ }
                        stdinClosed = true;
                    }
                    yield return null;
                }
                if (session.Process.HasExited)
                {
                    exitObserved = true;
                    exitNote = stdinClosed
                        ? "stdin EOF"
                        : "notifications/exit";
                }
                else
                {
                    try { session.Process.Kill(); }
                    catch (Exception) { /* already gone */ }
                    session.Process.WaitForExit(15000);
                    exitObserved = session.Process.HasExited;
                    exitNote = "killed after exit notification + EOF";
                }
                // ── drain both captures through shutdown: the pumps
                // reach EOF with the exit, then every trailing stdout
                // line and the whole stderr stream lands in the logs
                // the redaction audit covers — the deadline bounds it
                // so a wedged pipe can never hang the fixture.
                yield return session.DrainCaptures();
                session.Process.Dispose();
                // The passing path leaves no session for the
                // teardown — it must run without throwing and without
                // touching the captures.
                m_session = null;
            }
            Assert.That(exitObserved, Is.True,
                "the MCP server did not shut down (" + exitNote + ")");
            evidence.Add("mcp", "shutdown", "pass", exitNote);

            // ── redaction: the evalToken authority never crossed
            // either stdio stream — the audit covers every captured
            // stdout line AND the whole stderr capture, drained to EOF
            // through shutdown. A reader that faulted instead of
            // reaching EOF is named on the row, never hidden.
            var token =
                ServerDescriptor()?["evalToken"]?.ToString();
            if (!string.IsNullOrEmpty(token))
            {
                Assert.That(
                    session.StdoutLog.ToString().Contains(token!),
                    Is.False,
                    "the MCP stdout stream must never carry the " +
                    "evalToken");
                Assert.That(
                    session.StderrLog.ToString().Contains(token!),
                    Is.False,
                    "the MCP stderr stream must never carry the " +
                    "evalToken");
            }
            evidence.Add(
                "mcp", "redaction", "pass",
                "evalToken absent from every captured stdout + stderr " +
                "line (stdout " +
                (session.Stdout.Drained ? "EOF" : "INCOMPLETE") +
                ", stderr " +
                (session.Stderr.Drained ? "EOF" : "INCOMPLETE") +
                (session.Stdout.Error is null &&
                 session.Stderr.Error is null
                    ? ""
                    : "; pump error stdout=" +
                      (session.Stdout.Error?.GetType().Name ?? "none") +
                      " stderr=" +
                      (session.Stderr.Error?.GetType().Name ?? "none")) +
                ")");
            evidence.Persist("mcp-stdio-lifecycle");
        }

        // The tool result's payload: result.content[0].text parses as
        // the same {ok,data,errors} envelope the CLI prints (the server
        // ran with --format json), or result.structuredContent when the
        // server prefers it. Null when the call answered no usable
        // payload.
        private static JObject? ToolCallData(JObject response)
        {
            var result = response["result"] as JObject;
            if (result is null)
            {
                return null;
            }
            if (result["structuredContent"] is JObject structured)
            {
                return structured;
            }
            var text =
                (result["content"] as JArray)
                    ?[0]?["text"]?.ToString();
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }
            var brace = text!.IndexOf('{');
            if (brace < 0)
            {
                return null;
            }
            try
            {
                var parsed = JObject.Parse(text.Substring(brace));
                // The CLI-shaped answer nests the agent envelope one
                // level down — reuse the same finder the CLI suites
                // use.
                return AgentEnvelope(parsed);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // True when any captured stdout line parses as a JSON-RPC
        // message carrying an "error" object — the fail-closed answer
        // a parse error produces with id:null, which Request() can
        // never match to an outstanding call. FlushCaptures runs
        // first so lines still queued in the pump count too.
        private static bool CapturedErrorReply(McpSession session)
        {
            session.FlushCaptures();
            foreach (var line in session.StdoutLog.ToString()
                .Split('\n'))
            {
                if (line.Length == 0)
                {
                    continue;
                }
                JObject? message = null;
                try { message = JObject.Parse(line); }
                catch (Exception) { continue; }
                if (message?["error"] is JObject)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
