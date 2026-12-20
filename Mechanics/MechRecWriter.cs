using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace Stellar.RaidManager;

/// <summary>
/// Append-only JSON Lines writer for the Mechanic Recorder, gzip-compressed when the path ends in <c>.gz</c>. The game
/// thread only ENQUEUES (lock-free <see cref="ConcurrentQueue{T}"/> of <see cref="RecItem"/> value structs — no
/// allocation per item once the queue's segments exist): either a finished line (low-volume events: spawns, casts,
/// warns, tips, markers) or a small value record for the HIGH-VOLUME events (positions, buffs, HP, damage, player casts)
/// that THIS thread formats into JSON (MechRecWriter.Format.cs) — so the game thread builds no string for those.
/// A dedicated background thread owns the file: drains the queue every <see cref="DrainMs"/>, and every
/// <see cref="FlushMs"/> (or at once when <see cref="Flush"/> is signalled: mark / scene change / stop) flushes the
/// StreamWriter → GZipStream → FileStream. GZipStream.Flush is a zlib SYNC flush, so everything up to the last flush
/// is a readable deflate block: a crash loses at most ~2 s, and `gzip -dc` / our loader read a truncated file up to
/// there (gzip then complains about the missing trailer; the loader treats that as the end). <see cref="Close"/>
/// marks the writer closed and signals; the thread drains what's queued, then DISPOSES the gzip stream (final block +
/// CRC trailer = a complete .gz) and exits. Stop never waits; dispose / plugin unload pass a bounded wait, and a
/// ProcessExit hook finishes the file when the game quits with a recording running. IO faults land in
/// <see cref="Error"/>, never thrown.
/// </summary>
internal sealed partial class MechRecWriter
{
    private const int DrainMs = 250, FlushMs = 2000;

    private readonly ConcurrentQueue<RecItem> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private readonly bool _gzip;
    private volatile bool _closing, _flushNow;
    private long _bytes, _rawBytes;
    private EventHandler? _onExit;

    public string Path { get; }
    /// <summary>Bytes on disk (compressed size for a .gz), updated at every flush.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);
    /// <summary>Uncompressed JSON characters written so far.</summary>
    public long RawBytes => Interlocked.Read(ref _rawBytes);
    public string? Error { get; private set; }

    public MechRecWriter(string path)
    {
        Path = path;
        _gzip = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        _onExit = (_, _) => Close(1500);              // game quit with a recording running: finish the .gz trailer
        try { AppDomain.CurrentDomain.ProcessExit += _onExit; } catch { _onExit = null; }
        _thread = new Thread(Run) { IsBackground = true, Name = "MechRecWriter" };
        _thread.Start();
    }

    public void Enqueue(string line) { if (!_closing) _queue.Enqueue(new RecItem { Kind = RecKind.Line, R1 = line }); }
    public void Enqueue(in RecItem item) { if (!_closing) _queue.Enqueue(item); }
    public void Flush() { _flushNow = true; Signal(); }

    /// <summary>Marks the writer closed. <paramref name="waitMs"/> &gt; 0 = wait (bounded) for the thread to finish the
    /// file — dispose / unload / process exit; 0 = return at once (Stop).</summary>
    public void Close(int waitMs = 0)
    {
        _closing = true;
        Signal();
        if (waitMs > 0 && Thread.CurrentThread != _thread)
            try { _thread.Join(waitMs); } catch { }
    }

    private void Signal() { try { _signal.Set(); } catch (ObjectDisposedException) { } }

    private void Run()
    {
        FileStream? fs = null;
        StreamWriter? w = null;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            fs = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            Stream s = _gzip ? new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: false) : fs;
            w = new StreamWriter(s, new UTF8Encoding(false), 1 << 16);
            long lastFlush = Environment.TickCount64;
            while (true)
            {
                _signal.WaitOne(DrainMs);
                bool closing = _closing;               // read BEFORE draining so a last enqueue isn't lost
                while (_queue.TryDequeue(out var item)) Write(w, ref item);
                long now = Environment.TickCount64;
                if (closing || _flushNow || now - lastFlush >= FlushMs)
                {
                    _flushNow = false;
                    w.Flush();                         // StreamWriter → GZipStream (zlib sync flush) → FileStream
                    lastFlush = now;
                    Interlocked.Exchange(ref _bytes, fs.Position);
                }
                if (closing && _queue.IsEmpty) break;
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            try { if (w != null) w.Dispose(); else fs?.Dispose(); } catch { }   // Dispose = gzip final block + trailer
            try { if (fs != null) Interlocked.Exchange(ref _bytes, new FileInfo(Path).Length); } catch { }
            try { if (_onExit != null) AppDomain.CurrentDomain.ProcessExit -= _onExit; } catch { }
            _signal.Dispose();
        }
    }
}

internal enum RecKind : byte { Line, PosBegin, Pos, PosEnd, BuffAdd, BuffChange, BuffRemove, Hp, Death, Revive, Dmg, PCast, PSkill }

/// <summary>
/// One queued recorder item. <see cref="T"/> / <see cref="Srv"/> = the line's "t" (recorder clock ms) and "srv"
/// (CombatSnapshot.ServerNowMs), both read on the game thread at enqueue. The remaining fields are per kind — see
/// MechRecWriter.Format.cs, which is the one place that maps them to JSON keys.
/// </summary>
internal struct RecItem
{
    public RecKind Kind;
    public long T, Srv;
    public long U, U2;           // entity uuid; second uuid (fire / target / killer)
    public long A, B, C;         // dur, create | hp, max, shield | amount, absorbed, server ts
    public int I1, I2, I3, I4;   // bu, id, layer | skill, cu | element, source kind
    public float X, Y, Z, F;     // position + facing
    public int Flags;            // Dmg: RecFlags
    public object? R1, R2;       // Line: string | BuffAdd/BuffChange: int[] fx, long[] tgt
}

internal static class RecFlags
{
    public const int Heal = 1, Crit = 2, Lucky = 4, Dead = 8;
}
