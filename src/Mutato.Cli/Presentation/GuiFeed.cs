using System.Buffers;
using System.Text.Json;

namespace Mutato.Cli.Presentation;

/// <summary>
/// The GUI feed's writer (docs/run-gui/FEED.md): one JSON object per line, to every sink it was given — the
/// window's stdin, the <c>--gui-feed</c> file, or both. Like the run trace, it observes a run and never decides
/// anything in it, so nothing here may slow or stop the run.
/// <para>
/// A line is serialised on the caller's thread, so its <c>ms</c> is the moment of the event, and handed to each
/// sink's own queue. Each sink drains on a thread of its own, not the pool's, so a window that stops reading can't
/// hold up the file, a run that keeps the pool busy can't hold up either, and no caller ever waits on them. The
/// queues are unbounded rather than bounded: dropping a verdict would mislead the window, and blocking would slow
/// the run, so neither is allowed. A sink that falls behind collapses instead: of the progress-only events in what
/// it drains at once (<c>build</c>, <c>coverage</c>, <c>eta</c>), only the last of each is written, since each says
/// the whole of where things stand. Everything else is bounded by the catalog, a line or two per mutant. A reader
/// that stops altogether while its pipe stays open (a hung window) would still let the queue grow for as long as
/// the run lasts, so a sink with more than <see cref="MaxBacklog"/> characters queued and unwritten is dropped as a
/// failed one is, and its queue let go.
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

    private readonly TimeProvider time;
    private readonly long started;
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

    public GuiFeed(TimeProvider time, params (string Name, Stream Stream)[] outputs)
    {
        this.time = time;
        sinks = [.. outputs.Select(o => new Sink(o.Name, o.Stream, this))];
        started = time.GetTimestamp();
    }

    /// <summary>Milliseconds since the feed started, which is when <c>hello</c> is written.</summary>
    public double Ms => time.GetElapsedTime(started).TotalMilliseconds;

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
        /// <summary>Guards the queue; an object, since the drain waits on it (<see cref="Monitor.Wait(object)"/>).
        /// </summary>
        private readonly object gate = new();
        private readonly Queue<Entry> queue = new();
        private readonly Stream stream;
        private readonly GuiFeed owner;
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool completed;
        private volatile bool lost;
        private int lostOnce;
        private long backlog;

        public Sink(string name, Stream stream, GuiFeed owner)
        {
            Name = name;
            this.stream = stream;
            this.owner = owner;
            // A thread of its own, not the pool's: a run that keeps the pool busy can't hold up its feed, and a
            // window that stops reading blocks this thread rather than one the run needs.
            new Thread(Drain) { IsBackground = true, Name = $"gui feed: {name}" }.Start();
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
            lock (gate)
            {
                if (completed)
                {
                    return;
                }
                queue.Enqueue(e);
                if (queue.Count == 1)
                {
                    Monitor.Pulse(gate);
                }
            }
        }

        /// <summary>No more lines: the drain writes what is queued, then ends.</summary>
        private void Complete()
        {
            lock (gate)
            {
                completed = true;
                Monitor.Pulse(gate);
            }
        }

        /// <summary>Stops taking lines and says so, once: <paramref name="offThread"/> from under the feed's order
        /// lock, where <see cref="SinkLost"/>'s handler, which may emit, mustn't run.</summary>
        private void Fail(bool offThread = false)
        {
            lost = true;
            Complete();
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

        /// <summary>The next batch, everything queued at once, or null once the sink is completed and empty or lost.
        /// Waits for a line while there is none.</summary>
        private List<Entry>? Take()
        {
            lock (gate)
            {
                while (queue.Count == 0 && !completed)
                {
                    Monitor.Wait(gate);
                }
                if (queue.Count == 0 || lost)
                {
                    return null;
                }
                var batch = new List<Entry>(queue.Count);
                while (queue.TryDequeue(out var e))
                {
                    batch.Add(e);
                }
                return batch;
            }
        }

        private void Drain()
        {
            var text = new System.Text.StringBuilder();
            try
            {
                while (Take() is { } batch)
                {
                    Interlocked.Add(ref backlog, -batch.Sum(e => (long)e.Line.Length));

                    text.Clear();
                    foreach (var e in Collapse(batch))
                    {
                        text.Append(e.Line).Append('\n');
                    }
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
                    stream.Flush();
                }
            }
            catch (Exception)
            {
                // Whatever the stream threw, the sink is lost and never the run: on a thread of its own, an exception
                // let out would end the process.
                Fail();
            }
            finally
            {
                lock (gate)
                {
                    // Let go of what will never be written.
                    queue.Clear();
                }
                drained.TrySetResult();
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
            Complete();
            await Task.WhenAny(drained.Task, Task.Delay(patience, owner.time));
            if (!drained.Task.IsCompleted)
            {
                // Still blocked writing to a reader that stopped: closing under it fails that write, which ends the
                // drain. The stream is not ours to wait on any longer, and what it never took is said like a failure.
                Fail();
            }
            try
            {
                // Bounded too: closing a pipe under a blocked write can itself wait on that write.
                await Task.WhenAny(stream.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(1), owner.time));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Closed under a pending write, or by the other end first: either way it is closed.
            }
        }
    }
}
