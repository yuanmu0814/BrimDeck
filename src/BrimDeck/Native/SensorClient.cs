using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using BrimDeck.Core;

namespace BrimDeck.Native;

// Asks the sensor service (SensorSetup) for the processor's temperature and power, from the sampling thread: the service is
// started when it is not running (interactive users may start it, nothing more) and answers on its pipe. Nothing here needs
// administrator rights. Without the service, or while it starts, the reading is null and the other sources stand in
// (SystemSampler). Whether it is installed is looked at once, and again only after the settings page set it up or removed it
// (SensorSetup.Generation). A service that does not answer is started again after a pause that grows from StartPause to
// LongestPause, so a broken one costs nearly nothing. Only the system and this computer's signed-in users may open the pipe;
// what comes back is only numbers.
internal sealed class SensorClient : IDisposable
{
    private const double FirstAsk = 2, StartPause = 15, LongestPause = 600;
    private static readonly Lock PipeGate = new();
    private static NamedPipeClientStream? _sharedPipe;
    private int _generation = -1, _failures;
    private bool _installed;
    private double _nextAsk = double.NegativeInfinity;

    public SensorReport? Last { get; private set; }

    public SensorReport? Read(bool wanted, double now)
    {
        if (!wanted) { Close(); return Last = null; }
        if (_generation != SensorSetup.Generation) { _generation = SensorSetup.Generation; _installed = SensorSetup.ServiceInstalled; _failures = 0; _nextAsk = double.NegativeInfinity; }
        if (!_installed || now < _nextAsk) return Last;
        if (Ask(TimeSpan.FromMilliseconds(250), keepOpen: true) is { } report) { _failures = 0; return Last = report; }
        // Not answering: started (it stops itself when idle) and asked again shortly; failing again, the pause grows.
        Start();
        _failures++;
        _nextAsk = now + (_failures == 1 ? FirstAsk : Math.Min(LongestPause, StartPause * Math.Pow(2, _failures - 2)));
        return Last = null;
    }

    public void Close()
    {
        lock (PipeGate) { _sharedPipe?.Dispose(); _sharedPipe = null; }
    }

    public void Dispose() => Close();

    // One reading now, for the settings page: starts the service and waits a little for it.
    public static SensorReport? ReadOnce()
    {
        if (!SensorSetup.ServiceInstalled) return null;
        if (Ask(TimeSpan.FromMilliseconds(250), keepOpen: false) is { } report) return report;
        Start();
        return Ask(TimeSpan.FromSeconds(4), keepOpen: false);
    }

    private static void Start()
    {
        try
        {
            using var service = new ServiceController(SensorSetup.ServiceName);
            if (service.Status == ServiceControllerStatus.Stopped) service.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { MonitorLog.Note("sensor service", ex); }
    }

    private static SensorReport? Ask(TimeSpan connect, bool keepOpen)
    {
        lock (PipeGate)
        {
            // Try the existing persistent pipe first; if the service dropped it (idle or older one-shot service), reconnect once.
            if (_sharedPipe is { IsConnected: true } existing)
            {
                if (QueryPipe(existing, keepOpen: true, out bool eof) is { } reused)
                {
                    if (eof) { existing.Dispose(); _sharedPipe = null; }
                    return reused;
                }
                existing.Dispose(); _sharedPipe = null;
            }
            NamedPipeClientStream? pipe = null;
            try
            {
                // Identification: whoever answers on the pipe's name may learn who asks, never act as them.
                pipe = new NamedPipeClientStream(".", "BrimDeck.Sensors", PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                pipe.Connect(connect);
                var report = QueryPipe(pipe, keepOpen, out bool eof);
                if (report is not null && keepOpen && !eof)
                {
                    _sharedPipe = pipe;
                    pipe = null;
                }
                return report;
            }
            // A service that is not running times out: that is the usual answer and is not noted.
            catch (System.TimeoutException) { return null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { MonitorLog.Note("sensor service", ex); return null; }
            finally { pipe?.Dispose(); }
        }
    }

    private static SensorReport? QueryPipe(NamedPipeClientStream pipe, bool keepOpen, out bool eof)
    {
        eof = false;
        try
        {
            // "read2\n" asks a newer service to keep the pipe open and terminate each reply with "\n\n";
            // older services still match StartsWith("read") and close the pipe (eof == true).
            pipe.Write(keepOpen ? "read2\n"u8 : "read\n"u8);
            pipe.Flush();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            // A reply is a few hundred bytes: read into one pooled buffer, asked every second, and decoded from it.
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                int length = 0, read;
                while (length < buffer.Length)
                {
                    read = pipe.ReadAsync(buffer.AsMemory(length), timeout.Token).AsTask().GetAwaiter().GetResult();
                    if (read == 0) { eof = true; break; }
                    length += read;
                    if (keepOpen && length >= 2 && buffer[length - 1] == (byte)'\n' && buffer[length - 2] == (byte)'\n') break;
                }
                return length > 0 ? SensorReport.Parse(Encoding.UTF8.GetString(buffer, 0, length)) : null;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { eof = true; MonitorLog.Note("sensor service", ex); return null; }
    }
}
