#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Meadow.Debugging.DAP.Session;
using Newtonsoft.Json.Linq;

namespace Meadow.Debugging.Tests
{
    /// <summary>
    /// Minimal in-process DAP client that talks to a real MeadowDebugSession over pipes.
    /// </summary>
    public sealed class DapClient : IDisposable
    {
        private readonly MemoryPipe _toAdapter = new MemoryPipe();
        private readonly MemoryPipe _fromAdapter = new MemoryPipe();
        private readonly BlockingCollection<JObject> _messages = new BlockingCollection<JObject>();
        private readonly List<JObject> _all = new List<JObject>();
        private int _seq = 1;

        public DebugSession Session { get; }
        public Task SessionTask { get; }

        public DapClient(DebugSession? session = null)
        {
            Session = session ?? new MeadowDebugSession();
            SessionTask = Task.Run(() => Session.Start(_toAdapter, _fromAdapter));
            Task.Run(ReadLoop);
        }

        public int Send(string command, object? args = null)
        {
            var seq = _seq++;
            var json = new JObject
            {
                ["seq"] = seq,
                ["type"] = "request",
                ["command"] = command,
                ["arguments"] = args == null ? new JObject() : JToken.FromObject(args)
            }.ToString(Newtonsoft.Json.Formatting.None);
            var body = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            _toAdapter.Write(header, 0, header.Length);
            _toAdapter.Write(body, 0, body.Length);
            _toAdapter.Flush();
            return seq;
        }

        /// <summary>Waits for the first response to the given request.</summary>
        public JObject Response(int requestSeq, int timeoutMs = 5000)
            => Next(m => (string?)m["type"] == "response" && (int?)m["request_seq"] == requestSeq, timeoutMs);

        public JObject Call(string command, object? args = null) => Response(Send(command, args));

        public JObject Event(string name, int timeoutMs = 5000)
            => Next(m => (string?)m["type"] == "event" && (string?)m["event"] == name, timeoutMs);

        /// <summary>Messages seen so far (used to assert that no duplicate responses arrived).</summary>
        public IReadOnlyList<JObject> Seen
        {
            get { lock (_all) { return _all.ToArray(); } }
        }

        private JObject Next(Func<JObject, bool> match, int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                lock (_all)
                {
                    var hit = _all.Find(m => match(m) && !m.ContainsKey("_consumed"));
                    if (hit != null)
                    {
                        hit["_consumed"] = true;
                        return hit;
                    }
                }
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("Timed out waiting for DAP message");
                }
                Thread.Sleep(10);
            }
        }

        private void ReadLoop()
        {
            try
            {
                while (true)
                {
                    var length = -1;
                    var line = ReadLine(_fromAdapter);
                    if (line == null) return;
                    if (line.StartsWith("Content-Length:")) length = int.Parse(line.Substring(15).Trim());
                    ReadLine(_fromAdapter); // blank line
                    var buf = new byte[length];
                    var read = 0;
                    while (read < length)
                    {
                        var n = _fromAdapter.Read(buf, read, length - read);
                        if (n == 0) return;
                        read += n;
                    }
                    var msg = JObject.Parse(Encoding.UTF8.GetString(buf));
                    lock (_all) { _all.Add(msg); }
                }
            }
            catch (Exception)
            {
                // pipe closed
            }
        }

        private static string? ReadLine(Stream s)
        {
            var sb = new StringBuilder();
            while (true)
            {
                var b = s.ReadByte();
                if (b < 0) return sb.Length == 0 ? null : sb.ToString();
                if (b == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append((char)b);
            }
        }

        public void Dispose()
        {
            _toAdapter.Dispose();
            _fromAdapter.Dispose();
        }
    }
}

namespace Meadow.Debugging.Tests
{
    /// <summary>
    /// One-directional in-memory stream: writes become readable, reads block until data or close.
    /// </summary>
    public sealed class MemoryPipe : Stream
    {
        private readonly BlockingCollection<byte[]> _chunks = new BlockingCollection<byte[]>();
        private byte[] _current = new byte[0];
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_chunks.IsAddingCompleted) return;
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            try { _chunks.Add(copy); } catch (InvalidOperationException) { }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset >= _current.Length)
            {
                try
                {
                    if (!_chunks.TryTake(out var next, Timeout.Infinite)) return 0;
                    _current = next;
                    _offset = 0;
                }
                catch (InvalidOperationException) { return 0; }
            }
            var n = Math.Min(count, _current.Length - _offset);
            Buffer.BlockCopy(_current, _offset, buffer, offset, n);
            _offset += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_chunks.IsAddingCompleted) _chunks.CompleteAdding();
            base.Dispose(disposing);
        }
    }
}
