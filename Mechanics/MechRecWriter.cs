using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace Stellar.RaidManager;

/// <summary>
/// Append-only JSON Lines writer for the Mechanic Recorder. The game thread only ENQUEUES finished lines (lock-free
/// <see cref="ConcurrentQueue{T}"/>); a dedicated background thread owns the file, drains the queue and flushes about
/// once a second, or immediately when <see cref="Flush"/> is signalled (stop / scene change / dispose). Closing never
/// waits on the thread: <see cref="Close"/> just marks the writer closed and signals — the thread drains what's
/// queued, flushes, disposes the stream and exits. IO faults are captured into <see cref="Error"/>, never thrown.
/// </summary>
internal sealed class MechRecWriter
{
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private volatile bool _closing;
    private long _bytes;
    private readonly bool _append;

    public string Path { get; }
    public long Bytes => Interlocked.Read(ref _bytes);
    public string? Error { get; private set; }

    // append = keep the existing file; default truncates.
    public MechRecWriter(string path, bool append = false)
    {
        Path = path;
        _append = append;
        _thread = new Thread(Run) { IsBackground = true, Name = "MechRecWriter" };
        _thread.Start();
    }

    public void Enqueue(string line) { if (!_closing) _queue.Enqueue(line); }
    public void Flush() { try { _signal.Set(); } catch (ObjectDisposedException) { } }
    public void Close() { _closing = true; Flush(); }

    private void Run()
    {
        StreamWriter? w = null;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            w = new StreamWriter(new FileStream(Path, _append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16),
                                 new UTF8Encoding(false));
            while (true)
            {
                _signal.WaitOne(1000);
                bool closing = _closing;               // read BEFORE draining so a last enqueue isn't lost
                while (_queue.TryDequeue(out var line))
                {
                    w.Write(line);
                    w.Write('\n');
                    Interlocked.Add(ref _bytes, Encoding.UTF8.GetByteCount(line) + 1);
                }
                w.Flush();
                if (closing && _queue.IsEmpty) break;
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            try { w?.Dispose(); } catch { }
            _signal.Dispose();
        }
    }
}
