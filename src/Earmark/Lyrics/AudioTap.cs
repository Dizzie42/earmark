using System.Runtime.InteropServices;

namespace Earmark.Lyrics;

/// <summary>A source of 16 kHz mono audio for transcription.</summary>
interface IAudioFeed : IDisposable
{
    /// <summary>16 kHz mono samples, raised on a background thread.</summary>
    event Action<float[]>? Samples;
    event Action<string>? Failed;
    /// <summary>True when only Earmark's/Audible's audio is heard; false when it's all system audio.</summary>
    bool AppOnly { get; }
}

/// <summary>
/// Captures the audio rendered by a process tree (WASAPI process loopback, Windows 11 / build 20348+)
/// and delivers it both raw (interleaved float, capture format) and as 16 kHz mono for Whisper.
/// Optionally falls back to capturing all system audio on older Windows.
/// </summary>
sealed class AudioTap : IAudioFeed
{
    public const int SampleRate = 16000;

    public event Action<float[]>? Samples;
    /// <summary>Interleaved float frames in the capture format (<see cref="Rate"/>, <see cref="Channels"/>), gain applied.</summary>
    public event Action<float[]>? Frames;
    public event Action<string>? Failed;

    public bool AppOnly { get; private set; }
    public int Rate => _rate;
    public int Channels => _channels;
    public bool IsFloat => _float;
    /// <summary>Multiplier applied to captured audio (used to undo a deliberately low playback volume).</summary>
    public float Gain { get; set; } = 1f;

    readonly AutoResetEvent _packetReady = new(false);
    IAudioClient? _client;
    IAudioCaptureClient? _capture;
    Resampler? _resampler;
    Thread? _thread;
    bool _eventDriven, _float;
    int _rate, _channels;
    volatile bool _stop;

    AudioTap() { }

    public static Task<AudioTap> StartAsync(int processId, int rate = SampleRate, int channels = 1, bool allowSystemFallback = true) => Task.Run(async () =>
    {
        var tap = new AudioTap();
        try
        {
            try
            {
                tap._client = await ActivateProcessLoopbackAsync(processId);
                tap.AppOnly = true;
                tap.Initialize(eventDriven: true, rate, channels);
            }
            catch when (allowSystemFallback)
            {
                tap.Release();
                tap._client = ActivateSystemLoopback();
                tap.AppOnly = false;
                tap.Initialize(eventDriven: false, rate, channels);
            }
            tap.Begin();
            return tap;
        }
        catch
        {
            tap.Dispose();
            throw;
        }
    });

    void Initialize(bool eventDriven, int preferredRate, int preferredChannels)
    {
        const uint Loopback = 0x00020000;
        const uint EventCallback = 0x00040000;
        const uint AutoConvertPcm = 0x80000000;
        const uint SrcDefaultQuality = 0x08000000;
        const long BufferDuration = 2_000_000; // 200 ms in 100-ns units

        uint flags = Loopback | AutoConvertPcm | SrcDefaultQuality | (eventDriven ? EventCallback : 0u);

        // Float first (lossless for quiet audio), then 16-bit PCM; preferred layout first, then common ones.
        var layouts = new[] { (preferredRate, preferredChannels), (48000, 2), (44100, 2) };
        int hr = -1;
        foreach (bool useFloat in new[] { true, false })
        {
            foreach (var (rate, channels) in layouts)
            {
                var format = useFloat ? WaveFormatEx.Float32(rate, channels) : WaveFormatEx.Pcm16(rate, channels);
                hr = _client!.Initialize(0 /* shared */, flags, BufferDuration, 0, ref format, IntPtr.Zero);
                if (hr >= 0)
                {
                    _rate = rate;
                    _channels = channels;
                    _float = useFloat;
                    goto initialized;
                }
            }
        }
        Marshal.ThrowExceptionForHR(hr);

    initialized:
        if (eventDriven)
            Marshal.ThrowExceptionForHR(_client!.SetEventHandle(_packetReady.SafeWaitHandle.DangerousGetHandle()));

        var iid = typeof(IAudioCaptureClient).GUID;
        Marshal.ThrowExceptionForHR(_client!.GetService(ref iid, out var service));
        _capture = (IAudioCaptureClient)service;
        _eventDriven = eventDriven;
        if (_rate != SampleRate) _resampler = new Resampler(_rate, SampleRate);
    }

    void Begin()
    {
        Marshal.ThrowExceptionForHR(_client!.Start());
        _thread = new Thread(Run) { IsBackground = true, Name = "Earmark.AudioTap", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    void Run()
    {
        try
        {
            while (!_stop)
            {
                if (_eventDriven) _packetReady.WaitOne(100);
                else Thread.Sleep(20);
                if (_stop) break;
                Drain();
            }
        }
        catch (Exception ex)
        {
            if (!_stop) Failed?.Invoke(ex.Message);
        }
    }

    void Drain()
    {
        while (!_stop)
        {
            Marshal.ThrowExceptionForHR(_capture!.GetNextPacketSize(out uint packet));
            if (packet == 0) return;

            Marshal.ThrowExceptionForHR(_capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _));
            float[] interleaved;
            try
            {
                const uint Silent = 0x2; // AUDCLNT_BUFFERFLAGS_SILENT
                interleaved = ReadInterleaved(data, (int)frames, (flags & Silent) != 0);
            }
            finally
            {
                _capture.ReleaseBuffer(frames);
            }
            if (interleaved.Length == 0) continue;

            Frames?.Invoke(interleaved);
            var mono = Downmix(interleaved);
            var output = _resampler?.Process(mono) ?? mono;
            if (output.Length > 0) Samples?.Invoke(output);
        }
    }

    float[] ReadInterleaved(IntPtr data, int frames, bool silent)
    {
        var samples = new float[frames * _channels];
        if (silent || frames == 0 || data == IntPtr.Zero) return samples;

        if (_float)
        {
            Marshal.Copy(data, samples, 0, samples.Length);
        }
        else
        {
            var pcm = new short[samples.Length];
            Marshal.Copy(data, pcm, 0, pcm.Length);
            for (int i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;
        }

        float gain = Gain;
        if (gain != 1f)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
        }
        return samples;
    }

    float[] Downmix(float[] interleaved)
    {
        if (_channels == 1) return (float[])interleaved.Clone();
        int frames = interleaved.Length / _channels;
        var mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < _channels; c++) sum += interleaved[f * _channels + c];
            mono[f] = sum / _channels;
        }
        return mono;
    }

    public void Dispose()
    {
        _stop = true;
        _packetReady.Set();
        if (_thread != null && Thread.CurrentThread != _thread) _thread.Join(1000);
        try { _client?.Stop(); } catch { }
        Release();
        _packetReady.Dispose();
    }

    void Release()
    {
        try { if (_capture != null) Marshal.ReleaseComObject(_capture); } catch { }
        try { if (_client != null) Marshal.ReleaseComObject(_client); } catch { }
        _capture = null;
        _client = null;
    }

    // ───────────────────────── activation ─────────────────────────

    static async Task<IAudioClient> ActivateProcessLoopbackAsync(int processId)
    {
        var activation = new AudioClientActivationParams
        {
            ActivationType = 1,     // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            TargetProcessId = (uint)processId,
            ProcessLoopbackMode = 0 // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocHGlobal(paramsSize);
        IntPtr variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(activation, paramsPtr, false);
            var variant = new PropVariantBlob { vt = 65 /* VT_BLOB */, cbSize = (uint)paramsSize, pBlobData = paramsPtr };
            Marshal.StructureToPtr(variant, variantPtr, false);

            var handler = new ActivationHandler();
            var iid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(NativeMethods.ActivateAudioInterfaceAsync(
                @"VAD\Process_Loopback", ref iid, variantPtr, handler, out var operation));
            try
            {
                return await handler.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                GC.KeepAlive(operation);
                GC.KeepAlive(handler);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
            Marshal.FreeHGlobal(variantPtr);
        }
    }

    static IAudioClient ActivateSystemLoopback()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var device));
        var iid = typeof(IAudioClient).GUID;
        Marshal.ThrowExceptionForHR(device.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out var client));
        return (IAudioClient)client;
    }
}

/// <summary>Streaming linear resampler with a light low-pass when downsampling (mono).</summary>
sealed class Resampler
{
    readonly double _step;
    readonly float _alpha;
    float _lowPass, _last;
    double _pos;

    public Resampler(int fromRate, int toRate)
    {
        _step = (double)fromRate / toRate;
        _alpha = fromRate > toRate ? (float)(1 - Math.Exp(-2 * Math.PI * (toRate * 0.45) / fromRate)) : 1f;
    }

    public float[] Process(float[] input)
    {
        if (_alpha < 1f)
        {
            for (int i = 0; i < input.Length; i++)
            {
                _lowPass += _alpha * (input[i] - _lowPass);
                input[i] = _lowPass;
            }
        }

        var output = new List<float>((int)(input.Length / _step) + 2);
        while (true)
        {
            int i = (int)Math.Floor(_pos);
            if (i + 1 >= input.Length) break;
            float a = i < 0 ? _last : input[i];
            float b = input[i + 1];
            output.Add(a + (b - a) * (float)(_pos - i));
            _pos += _step;
        }
        _pos -= input.Length;
        if (input.Length > 0) _last = input[^1];
        return output.ToArray();
    }
}

// ───────────────────────── Core Audio interop ─────────────────────────
// Public so the COM marshaller can expose them to Windows.

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
{
    readonly TaskCompletionSource<IAudioClient> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<IAudioClient> Completion => _tcs.Task;

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
    {
        try
        {
            operation.GetActivateResult(out int hr, out object? activated);
            if (hr < 0 || activated == null)
                _tcs.TrySetException(Marshal.GetExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004005)) ?? new COMException("Audio activation failed", hr));
            else
                _tcs.TrySetResult((IAudioClient)activated);
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort Size;

    public static WaveFormatEx Float32(int rate, int channels) => new()
    {
        FormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
        Channels = (ushort)channels,
        SamplesPerSec = (uint)rate,
        BitsPerSample = 32,
        BlockAlign = (ushort)(channels * 4),
        AvgBytesPerSec = (uint)(rate * channels * 4),
        Size = 0,
    };

    public static WaveFormatEx Pcm16(int rate, int channels) => new()
    {
        FormatTag = 1, // WAVE_FORMAT_PCM
        Channels = (ushort)channels,
        SamplesPerSec = (uint)rate,
        BitsPerSample = 16,
        BlockAlign = (ushort)(channels * 2),
        AvgBytesPerSec = (uint)(rate * channels * 2),
        Size = 0,
    };
}

[StructLayout(LayoutKind.Sequential)]
public struct AudioClientActivationParams
{
    public int ActivationType;
    public uint TargetProcessId;
    public int ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential)]
public struct PropVariantBlob
{
    public ushort vt;
    public ushort wReserved1, wReserved2, wReserved3;
    public uint cbSize;
    public IntPtr pBlobData;
}

static class NativeMethods
{
    [DllImport("Mmdevapi.dll", ExactSpelling = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
public class MMDeviceEnumeratorCom { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioClient
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, [In] ref WaveFormatEx format, IntPtr audioSessionGuid);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
}

[ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAgileObject { }
