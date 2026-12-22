using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SousTitresFR.Audio;

#pragma warning disable CS0618
public sealed class SystemAudioCapture : IDisposable
{
    public const int TargetSampleRate = 16000;

    private readonly object _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private string? _activeRenderDeviceId;
    private System.Threading.Timer? _devicePollTimer;

    private WasapiLoopbackCapture? _loopback;
    private BufferedWaveProvider? _loopBuffer;
    private ISampleProvider? _loopMono16k;

    private WasapiCapture? _mic;
    private BufferedWaveProvider? _micBuffer;
    private ISampleProvider? _micMono16k;

    private readonly float[] _readScratch = new float[16000];
    private readonly float[] _micScratch = new float[16000];
    private bool _includeSystemAudio = true;
    private bool _includeMicrophone;
    private bool _isPaused;
    private bool _disposed;

    public event Action<float[], int>? SamplesAvailable;
    public event Action<string>? StatusMessage;

    public bool IncludeSystemAudio
    {
        get => _includeSystemAudio;
        set
        {
            if (_includeSystemAudio == value) return;
            _includeSystemAudio = value;
            RestartCapture();
        }
    }

    public bool IncludeMicrophone
    {
        get => _includeMicrophone;
        set
        {
            if (_includeMicrophone == value) return;
            _includeMicrophone = value;
            RestartCapture();
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _enumerator ??= new MMDeviceEnumerator();
            StartInternal();
            _devicePollTimer ??= new System.Threading.Timer(CheckDefaultDeviceChanged, null, 2000, 2000);
        }
    }

    private void CheckDefaultDeviceChanged(object? state)
    {
        if (_disposed) return;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var current = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (!string.Equals(current.ID, _activeRenderDeviceId, StringComparison.Ordinal))
            {
                RestartCapture();
            }
        }
        catch
        {
            // Device temporarily unavailable during switch
        }
    }

    public void RestartCapture()
    {
        lock (_lock)
        {
            if (_disposed) return;
            StopStreamsInternal();
            StartInternal();
        }
    }

    private void StartInternal()
    {
        if (_includeSystemAudio)
        {
            try
            {
                var renderDevice = _enumerator!.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _activeRenderDeviceId = renderDevice.ID;
                _loopback = new WasapiLoopbackCapture(renderDevice);
                _loopBuffer = new BufferedWaveProvider(_loopback.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };
                _loopMono16k = BuildMono16kPipeline(_loopBuffer);
                _loopback.DataAvailable += OnLoopbackDataAvailable;
                _loopback.RecordingStopped += (_, _) => { };
                _loopback.StartRecording();
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"Audio système indisponible : {ex.Message}");
            }
        }

        if (_includeMicrophone)
        {
            try
            {
                var micDevice = _enumerator!.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                _mic = new WasapiCapture(micDevice);
                _micBuffer = new BufferedWaveProvider(_mic.WaveFormat)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };
                _micMono16k = BuildMono16kPipeline(_micBuffer);
                _mic.DataAvailable += OnMicDataAvailable;
                _mic.StartRecording();
            }
            catch
            {
                // Mic optional; ignore if none connected
            }
        }
    }

    private static ISampleProvider BuildMono16kPipeline(IWaveProvider source)
    {
        ISampleProvider samples = source.ToSampleProvider();
        if (samples.WaveFormat.Channels > 1)
        {
            samples = new MultiChannelToMonoProvider(samples);
        }
        if (samples.WaveFormat.SampleRate != TargetSampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, TargetSampleRate);
        }
        return samples;
    }

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_isPaused || e.BytesRecorded <= 0) return;

        float[]? chunk = null;
        int readCount = 0;

        lock (_lock)
        {
            if (_loopBuffer == null || _loopMono16k == null) return;
            _loopBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            readCount = _loopMono16k.Read(_readScratch.AsSpan());
            if (readCount > 0)
            {
                chunk = new float[readCount];
                Array.Copy(_readScratch, chunk, readCount);
            }
        }

        if (chunk != null && readCount > 0)
        {
            SamplesAvailable?.Invoke(chunk, readCount);
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (_isPaused || !_includeMicrophone || e.BytesRecorded <= 0) return;

        float[]? chunk = null;
        int readCount = 0;

        lock (_lock)
        {
            if (_micBuffer == null || _micMono16k == null) return;
            _micBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            readCount = _micMono16k.Read(_micScratch.AsSpan());
            if (readCount > 0)
            {
                chunk = new float[readCount];
                Array.Copy(_micScratch, chunk, readCount);
            }
        }

        if (chunk != null && readCount > 0)
        {
            SamplesAvailable?.Invoke(chunk, readCount);
        }
    }

    private void StopStreamsInternal()
    {
        if (_loopback != null)
        {
            try { _loopback.StopRecording(); } catch { }
            _loopback.Dispose();
            _loopback = null;
        }
        _loopBuffer = null;
        _loopMono16k = null;

        if (_mic != null)
        {
            try { _mic.StopRecording(); } catch { }
            _mic.Dispose();
            _mic = null;
        }
        _micBuffer = null;
        _micMono16k = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _devicePollTimer?.Dispose();
            StopStreamsInternal();
            _enumerator?.Dispose();
        }
    }

    private sealed class MultiChannelToMonoProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; }

        public MultiChannelToMonoProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public int Read(Span<float> buffer)
        {
            int needed = buffer.Length * _channels;
            if (_buffer.Length < needed) _buffer = new float[needed];
            int read = _source.Read(_buffer.AsSpan(0, needed));
            int frames = read / _channels;
            float inv = 1.0f / _channels;
            for (int i = 0; i < frames; i++)
            {
                float sum = 0f;
                int baseIdx = i * _channels;
                for (int c = 0; c < _channels; c++)
                    sum += _buffer[baseIdx + c];
                buffer[i] = sum * inv;
            }
            return frames;
        }
    }
}
#pragma warning restore CS0618
