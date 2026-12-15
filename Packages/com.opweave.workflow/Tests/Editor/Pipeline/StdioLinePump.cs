#nullable enable
// T-W3.8-03 correction — the single-consumer-per-stream line pump for
// spawned stdio servers (the `unity mcp` child). ONE dedicated reader
// task loops the blocking StreamReader.ReadLine() into a thread-safe
// queue — the only reader that stream ever has, so no overlapping
// ReadLineAsync can strand a pending task, fault a second read or
// drop/interleave lines (the P1-1 defect the periodic-restart read
// carried). The consumer drains the queue while it pumps Editor
// frames; nothing here blocks the main thread.
//
// Pure BCL — no UnityEngine/UnityEditor reference — so the same file
// also compiles into the worker-local .NET harness that exercises the
// queue logic without the Editor.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace OpWeave.Pipeline.Tests
{
    /// <summary>
    /// One redirected stream's sole reader: a dedicated task that
    /// enqueues every line the child writes, then signals end-of-stream
    /// — including the trailing lines emitted around process exit — so
    /// the capture is complete before the fixture inspects it. A
    /// failure inside the reader (a broken pipe, a disposed stream) is
    /// recorded on <see cref="Error"/>, never thrown through the
    /// consuming coroutine.
    /// </summary>
    internal sealed class StdioLinePump
    {
        private readonly ConcurrentQueue<string> _lines =
            new ConcurrentQueue<string>();
        private volatile bool _eof;
        private volatile Exception? _error;
        private readonly Task _reader;

        internal StdioLinePump(StreamReader stream)
        {
            if (stream is null)
            {
                throw new ArgumentNullException(nameof(stream));
            }
            _reader = Task.Run(() =>
            {
                try
                {
                    for (var line = stream.ReadLine();
                         line is not null;
                         line = stream.ReadLine())
                    {
                        _lines.Enqueue(line);
                    }
                }
                catch (Exception exception)
                {
                    _error = exception;
                }
                finally
                {
                    _eof = true;
                }
            });
        }

        // The next captured line in wire order; false while the queue is
        // momentarily empty — the reader may still be mid-line, so an
        // empty answer alone never means the stream ended.
        internal bool TryDequeue(out string? line) =>
            _lines.TryDequeue(out line);

        // The reader reached the stream's end (or died on it): every
        // byte the child wrote is either already queued or
        // unrecoverable — no further line can appear.
        internal bool Eof => _eof;

        // Eof AND the queue empty — the capture is complete and can be
        // inspected.
        internal bool Drained => _eof && _lines.IsEmpty;

        // The failure that ended the reader when it died instead of
        // reaching EOF — surfaced in evidence notes, never rethrown.
        internal Exception? Error => _error;

        // The reader task itself — a teardown that needs a hard bound
        // can Wait() it briefly after the child exits.
        internal Task Reader => _reader;
    }
}
