using System.Runtime.InteropServices;
using BrimDeck.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace BrimDeck.Native;

// Captures what one player process renders (Windows 10 build 20348 and later), or with exclude
// what every other process renders, and feeds it to the level-bar analysis. Samples stay in memory and are discarded after analysis.
// Create, read and dispose on the same MTA thread.
internal sealed class ProcessLoopbackCapture : IDisposable
{
    private const string ProcessLoopbackDevice = "VAD\\Process_Loopback";
    private static readonly Guid AudioClientId = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly WaveFormat Format = new(44100, 16, 1);
    private readonly AudioClient _client;
    private readonly AudioCaptureClient _capture;
    private float[] _buffer = new float[4096];
    private double _analysed = double.NegativeInfinity;
    public const double AnalysisInterval = 1 / 15d;
    public AutoResetEvent Ready { get; } = new(false);
    public EqualizerSignal Signal { get; } = new(Format.SampleRate);
    public uint ProcessId { get; }
    public double StartedAt { get; } = AudioLevelMeter.Now;
    // When a sample last stood above silence (AudioLevelMeter.Now); read on the UI thread too (Heard).
    private double _lastSound = double.NegativeInfinity;
    private int _silentFrames;
    private bool _settledSilent;
    public double LastSound => Volatile.Read(ref _lastSound);
    // Whether anything has been heard since the capture started; until then the session peaks drive the bars (AudioLevelMeter).
    public bool Heard => LastSound > double.NegativeInfinity;
    // True once a full analysis window of silence has been pushed and nothing has been heard for half a second.
    public bool IsSilent(double now) => Volatile.Read(ref _silentFrames) >= EqualizerSignal.WindowSize && now - Math.Max(StartedAt, LastSound) > .5;

    private ProcessLoopbackCapture(uint processId, AudioClient client)
    {
        ProcessId = processId; _client = client;
        // The documented process loopback flags; the engine converts to the requested PCM format.
        _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm, 0, 0, Format, Guid.Empty);
        _client.SetEventHandle(Ready.SafeWaitHandle.DangerousGetHandle());
        _capture = _client.AudioCaptureClient;
        _client.Start();
    }

    public static ProcessLoopbackCapture? TryStart(uint processId, bool exclude = false)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return null;
        IntPtr parameters = IntPtr.Zero, variant = IntPtr.Zero;
        AudioClient? client = null;
        try
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS: activation type, then AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS.
            parameters = Marshal.AllocHGlobal(12);
            Marshal.WriteInt32(parameters, 0, 1);                 // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(parameters, 4, (int)processId);    // TargetProcessId
            Marshal.WriteInt32(parameters, 8, exclude ? 1 : 0);   // PROCESS_LOOPBACK_MODE_EXCLUDE_ or _INCLUDE_TARGET_PROCESS_TREE
            // PROPVARIANT holding a VT_BLOB that points at the parameters.
            variant = Marshal.AllocHGlobal(Marshal.SizeOf<BlobVariant>());
            Marshal.StructureToPtr(new BlobVariant { Type = 65, Size = 12, Data = parameters }, variant, false);
            var completion = new ActivationCompletion();
            ActivateAudioInterfaceAsync(ProcessLoopbackDevice, AudioClientId, variant, completion, out _);
            if (!completion.Done.Wait(TimeSpan.FromSeconds(2)) || completion.Result < 0 || completion.Interface is not IAudioClient audio) return null;
            client = new AudioClient(audio);
            return new ProcessLoopbackCapture(processId, client);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client?.Dispose();
            return null;
        }
        finally
        {
            if (variant != IntPtr.Zero) Marshal.FreeHGlobal(variant);
            if (parameters != IntPtr.Zero) Marshal.FreeHGlobal(parameters);
        }
    }

    // Moves every waiting packet into the analysis. Returns false when the stream failed.
    public bool Drain(double now)
    {
        try
        {
            for (int frames = _capture.GetNextPacketSize(); frames > 0; frames = _capture.GetNextPacketSize())
            {
                IntPtr data = _capture.GetBuffer(out frames, out var flags);
                // No packet after all (AUDCLNT_S_BUFFER_EMPTY): the frame count is 0 and no data pointer is given, and a packet
                // of that size needs no release. Copying from it threw on the meter's thread, which ended BrimDeck.
                if (frames <= 0) break;
                int count = frames * Format.Channels;
                bool silentPacket = (flags & AudioClientBufferFlags.Silent) != 0 || data == IntPtr.Zero;
                bool audible = false;
                if (silentPacket)
                {
                    _capture.ReleaseBuffer(frames);
                    if (_silentFrames >= EqualizerSignal.WindowSize) continue;
                    _silentFrames = Math.Min(EqualizerSignal.WindowSize, _silentFrames + frames);
                    if (_buffer.Length < count) _buffer = new float[count];
                    Array.Clear(_buffer, 0, count);
                    Signal.Push(_buffer.AsSpan(0, count), Format.Channels, now);
                    _settledSilent = false;
                    continue;
                }
                if (_buffer.Length < count) _buffer = new float[count];
                // Single-pass direct read from WASAPI native PCM buffer into float samples (zero intermediate short[] copy).
                unsafe
                {
                    short* src = (short*)data;
                    const float inv = 1f / 32768f;
                    for (int i = 0; i < count; i++)
                    {
                        float sample = src[i] * inv;
                        _buffer[i] = sample;
                        if (!audible && MathF.Abs(sample) > 1e-4f) audible = true;
                    }
                }
                _capture.ReleaseBuffer(frames);
                if (audible)
                {
                    _silentFrames = 0; _settledSilent = false;
                    Volatile.Write(ref _lastSound, now);
                    Signal.Push(_buffer.AsSpan(0, count), Format.Channels, now);
                }
                else
                {
                    if (_silentFrames >= EqualizerSignal.WindowSize) continue;
                    _silentFrames = Math.Min(EqualizerSignal.WindowSize, _silentFrames + frames);
                    Signal.Push(_buffer.AsSpan(0, count), Format.Channels, now);
                    _settledSilent = false;
                }
            }
            // The bars move 30 times a second (MainWindow.TickMusic) and read the analyses in between, so 30 analyses serve them.
            // Packets arrive about every 10 ms and are drained as each arrives (AudioLevelMeter): the stream keeps only a few
            // tens of ms whatever buffer is asked for, and draining once per analysis lost about 2 % of the audio unflagged. An
            // analysis is due a few ms early, so it lands every third packet rather than every fourth.
            if (now - _analysed >= AnalysisInterval - .005)
            {
                _analysed = now;
                if (_silentFrames >= EqualizerSignal.WindowSize && now - Math.Max(StartedAt, LastSound) > 2.5)
                {
                    if (!_settledSilent) { _settledSilent = true; Signal.Advance(now); }
                }
                else Signal.Advance(now);
            }
            return true;
        }
        // Whatever goes wrong with the stream, the caller stops this capture and looks for the audio again; nothing thrown here
        // may leave the meter's thread, where it would end the process.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    public void Dispose()
    {
        try { _client.Stop(); } catch (COMException) { }
        _capture.Dispose(); _client.Dispose(); Ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public uint Size;
        public IntPtr Data;
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    // The activation completes on a system worker thread, so the handler must be agile.
    [ComVisible(true)]
    private sealed class ActivationCompletion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public ManualResetEventSlim Done { get; } = new(false);
        public int Result { get; private set; } = -1;
        public object? Interface { get; private set; }
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try { operation.GetActivateResult(out int result, out object activated); Result = result; Interface = activated; }
            catch (COMException ex) { Result = ex.HResult; }
            finally { Done.Set(); }
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams, IActivateAudioInterfaceCompletionHandler completionHandler, out IActivateAudioInterfaceAsyncOperation activationOperation);
}
