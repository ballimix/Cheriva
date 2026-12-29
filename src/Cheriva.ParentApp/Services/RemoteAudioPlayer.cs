using NAudio.Wave;

namespace Cheriva.ParentApp.Services;

/// <summary>
/// Plays incoming 24 kHz, 16-bit mono PCM audio chunks streamed from the child desktop or microphone.
/// Uses a tight low-latency jitter buffer with overflow discard and supports gain scaling (0.0x mute up to 10.0x / 1000% boost).
/// </summary>
public sealed class RemoteAudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private BufferedWaveProvider? _buffer;
    private WaveOutEvent? _waveOut;
    private float _gain = 1.0f;
    private bool _isPlaying;
    private bool _disposed;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0.0f, 10.0f));
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _isPlaying) return;

            try
            {
                var format = new WaveFormat(24000, 16, 1);
                _buffer = new BufferedWaveProvider(format)
                {
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromMilliseconds(450)
                };
                _waveOut = new WaveOutEvent { DesiredLatency = 90 };
                _waveOut.Init(_buffer);
                _waveOut.Play();
                _isPlaying = true;
            }
            catch
            {
                StopInternal();
            }
        }
    }

    /// <summary>
    /// Queues a PCM16 chunk for playback (applying current Gain with soft limiting) and returns its normalized RMS level (0.0 to 1.0).
    /// </summary>
    public double AddSamplesAndGetLevel(byte[] pcmBytes)
    {
        if (pcmBytes.Length < 2) return 0.0;

        float gain = Gain;
        byte[] toPlay = pcmBytes;
        double sumSq = 0;
        int samples = pcmBytes.Length / 2;

        if (Math.Abs(gain - 1.0f) > 0.001f)
        {
            toPlay = new byte[pcmBytes.Length];
            for (int i = 0; i < samples; i++)
            {
                short raw = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                double scaled = (raw / 32768.0) * gain;
                if (Math.Abs(scaled) > 0.85)
                {
                    double sign = Math.Sign(scaled);
                    double excess = Math.Abs(scaled) - 0.85;
                    scaled = sign * (0.85 + 0.15 * Math.Tanh(excess / 0.15));
                }
                sumSq += scaled * scaled;
                int sampleInt = (int)Math.Clamp(Math.Round(scaled * 32767.0), short.MinValue, short.MaxValue);
                toPlay[i * 2] = (byte)(sampleInt & 0xFF);
                toPlay[i * 2 + 1] = (byte)((sampleInt >> 8) & 0xFF);
            }
        }
        else
        {
            for (int i = 0; i < samples; i++)
            {
                short s = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
                double norm = s / 32768.0;
                sumSq += norm * norm;
            }
        }

        lock (_gate)
        {
            if (!_isPlaying || _buffer is null) return 0.0;
            _buffer.AddSamples(toPlay, 0, toPlay.Length);
        }

        return Math.Sqrt(sumSq / samples);
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        _isPlaying = false;
        if (_waveOut is not null)
        {
            try { _waveOut.Stop(); } catch { }
            try { _waveOut.Dispose(); } catch { }
            _waveOut = null;
        }
        _buffer?.ClearBuffer();
        _buffer = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopInternal();
        }
    }
}
