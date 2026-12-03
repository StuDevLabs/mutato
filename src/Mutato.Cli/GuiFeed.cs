using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Mutato.Cli;

/// <summary>
/// The GUI feed's writer (docs/run-gui/FEED.md): one JSON object per line, to every sink it was given — the
/// window's stdin, the <c>--gui-feed</c> file, or both. Like the run trace, it observes a run and never decides
/// anything in it, so nothing here may slow or stop the run.
/// <para>
/// A line is serialised on the caller's thread, so its <c>ms</c> is the moment of the event, and handed to each
/// sink's own queue. Each sink drains on a task of its own, so a window that stops reading can't hold up the
/// file, and no caller ever waits on either. The queues are unbounded rather than bounded: dropping a verdict
/// would mislead the window, and blocking would slow the run, so neither is allowed. A sink that falls behind
/// collapses instead: of the progress-only events in what it drains at once (<c>build</c>, <c>coverage</c>,
/// <c>eta</c>), only the last of each is written, since each says the whole of where things stand. Everything
/// else is bounded by the catalog, a line or two per mutant. A reader that stops altogether while its pipe stays
/// open (a hung window) would still let the queue grow for as long as the run lasts, so a sink with more than
/// <see cref="MaxBacklog"/> characters queued and unwritten is dropped as a failed one is, and its queue let go.
/// </para>
/// <para>
/// A sink whose write fails (the window was closed, the disk filled) is dropped, and <see cref="SinkLost"/> says
/// so once. The rest carry on.
/// </para>
/// </summary>
internal sealed class GuiFeed : IAsyncDisposable
{
    /// <summary>The schema <c>hello</c> names (FEED.md).</summary>
    public const int Schema = 1;

    private readonly Stopwatch clock = new();
    private readonly List<Sink> sinks;
    private int closed;

    /// <summary>The most a sink may have queued and unwritten, in characters, before it's dropped. A reader that keeps
    /// up never gets near it: the largest line is the catalog, the run's source once over.</summary>
    internal long MaxBacklog
    {
        get; init;
    } = 128L << 20;

    /// <summary>Said once per sink that stops taking lines, with its name.</summary>
    public event Action<string>? SinkLost;

    public GuiFeed(params (string Name, Stream Stream)[] outputs)
    {
        sinks = [.. outputs.Select(o => new Sink(o.Name, o.Stream, this))];
        clock.Start();
    }

    /// <summary>Milliseconds since the feed started, which is when <c>hello</c> is written.</summary>
    public double Ms => clock.Elapsed.TotalMilliseconds;

    /// <summary>Whether any sink still takes lines.</summary>
    public bool Live => sinks.Any(s => !s.Lost);

    /// <summary>Writes one event: <c>ev</c> and <c>ms</c>, then whatever <paramref name="fields"/> writes.
    /// <paramref name="progress"/> marks an event a later one of the same name supersedes, which a sink that has
    /// fallen behind may skip. Never throws.</summary>
    public void Emit(string ev, Action<Utf8JsonWriter>? fields = null, bool progress = false)
    {
        if (Volatile.Read(ref closed) != 0)
        {
            return;
        }

        string body;
        try
        {
            body = Fields(ev, fields);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            // A field the writer refused (a lone surrogate in a test name): the event is lost, never the run.
            return;
        }

        // The clock is read and the line queued under one lock, so the feed's lines are in the order of their ms
        // whichever threads wrote them. The fields, a catalog's whole source included, were written before it.
        lock (order)
        {
            var line = Join(body, Ms);
            foreach (var s in sinks)
            {
                s.Post(new Entry(line, progress ? ev : null));
            }
        }
    }

    private readonly Lock order = new();

    /// <summary>One event as its line, without the newline.</summary>
    internal static string Line(string ev, double ms, Action<Utf8JsonWriter>? fields) => Join(Fields(ev, fields), ms);

    /// <summary>The event as an object of <c>ev</c> and its fields, with no <c>ms</c> yet.</summary>
    private static string Fields(string ev, Action<Utf8JsonWriter>? fields)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        // Relaxed: the feed is read as JSON and never embedded in HTML, so "←", "+" and "'" can stay as they are.
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = false,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            w.WriteStartObject();
            w.WriteString("ev", ev);
            fields?.Invoke(w);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary><paramref name="body"/> with <c>ms</c> put second, after <c>ev</c>: the first field ends at the first
    /// comma or the closing brace, since <c>ev</c>'s value is a name with neither in it.</summary>
    private static string Join(string body, double ms)
    {
        var cut = body.IndexOf(',') is var comma and >= 0 ? comma : body.Length - 1;
        var stamp = Math.Round(ms, 1).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(body.AsSpan(0, cut), ",\"ms\":", stamp, body.AsSpan(cut));
    }

    /// <summary>Writes out what is queued and closes every sink: the end of the feed, which the window reads as EOF.
    /// A sink that hasn't drained within <paramref name="patience"/> is abandoned with whatever it has written, so a
    /// window that stopped reading can't hold up the run's exit.</summary>
    public async Task CloseAsync(TimeSpan patience)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
        {
            return;
        }

        await Task.WhenAll(sinks.Select(s => s.CloseAsync(patience)));
    }

    public ValueTask DisposeAsync() => new(CloseAsync(TimeSpan.FromSeconds(3)));

    private void Lose(Sink s) => SinkLost?.Invoke(s.Name);

    private readonly record struct Entry(string Line, string? ProgressKey);

    private sealed class Sink
    {
        private readonly Channel<Entry> queue = Channel.CreateUnbounded<Entry>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly Stream stream;
        private readonly GuiFeed owner;
        private readonly Task drain;
        private volatile bool lost;
        private int lostOnce;
        private long backlog;

        public Sink(string name, Stream stream, GuiFeed owner)
        {
            Name = name;
            this.stream = stream;
            this.owner = owner;
            drain = Task.Run(DrainAsync);
        }

        public string Name
        {
            get;
        }

        public bool Lost => lost;

        public void Post(Entry e)
        {
            if (lost)
            {
                return;
            }
            if (Interlocked.Add(ref backlog, e.Line.Length) > owner.MaxBacklog)
            {
                // Stuck in a write to a reader that stopped: closing the stream under it fails that write, which
                // ends the drain and lets the queue go. Off this thread, which holds the feed's order lock.
                Fail(offThread: true);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await stream.DisposeAsync();
                    }
                    catch (Exception x) when (x is IOException or ObjectDisposedException
                                                  or InvalidOperationException)
                    {
                        // Closed under the pending write: closed either way.
                    }
                });
                return;
            }
            queue.Writer.TryWrite(e);
        }

        /// <summary>Stops taking lines and says so, once: <paramref name="offThread"/> from under the feed's order
        /// lock, where <see cref="SinkLost"/>'s handler, which may emit, mustn't run.</summary>
        private void Fail(bool offThread = false)
        {
            lost = true;
            queue.Writer.TryComplete();
            if (Interlocked.Exchange(ref lostOnce, 1) == 0)
            {
                if (offThread)
                {
                    ThreadPool.QueueUserWorkItem(_ => owner.Lose(this));
                }
                else
                {
                    owner.Lose(this);
                }
            }
        }

        private async Task DrainAsync()
        {
            var batch = new List<Entry>();
            var text = new System.Text.StringBuilder();
            try
            {
                while (await queue.Reader.WaitToReadAsync())
                {
                    batch.Clear();
                    var taken = 0L;
                    while (queue.Reader.TryRead(out var e))
                    {
                        batch.Add(e);
                        taken += e.Line.Length;
                    }
                    Interlocked.Add(ref backlog, -taken);

                    text.Clear();
                    foreach (var e in Collapse(batch))
                    {
                        text.Append(e.Line).Append('\n');
                    }
                    var bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
                    await stream.WriteAsync(bytes);
                    await stream.FlushAsync();
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException
                                          or InvalidOperationException or UnauthorizedAccessException)
            {
                Fail();
                while (queue.Reader.TryRead(out _))
                {
                    // Let go of what will never be written.
                }
            }
        }

        /// <summary>The batch in order, without a progress event a later one of the same name supersedes.</summary>
        internal static IEnumerable<Entry> Collapse(List<Entry> batch)
        {
            Dictionary<string, int>? last = null;
            for (var i = 0; i < batch.Count; i++)
            {
                if (batch[i].ProgressKey is { } key)
                {
                    (last ??= new Dictionary<string, int>(StringComparer.Ordinal))[key] = i;
                }
            }
            for (var i = 0; i < batch.Count; i++)
            {
                if (batch[i].ProgressKey is { } key && last![key] != i)
                {
                    continue;
                }
                yield return batch[i];
            }
        }

        public async Task CloseAsync(TimeSpan patience)
        {
            queue.Writer.TryComplete();
            await Task.WhenAny(drain, Task.Delay(patience));
            if (!drain.IsCompleted)
            {
                // Still blocked writing to a reader that stopped: closing under it fails that write, which ends the
                // drain. The stream is not ours to wait on any longer, and what it never took is said like a failure.
                Fail();
            }
            try
            {
                // Bounded too: closing a pipe under a blocked write can itself wait on that write.
                await Task.WhenAny(stream.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(1)));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed under a pending write, or by the other end first: either way it is closed.
            }
        }
    }
}
