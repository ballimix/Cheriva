using NAudio.Wave;

namespace Cheriva.ParentApp.Services;

/// <summary>
/// Plays incoming 24 kHz, 16-bit mono PCM audio chunks streamed from the child desktop.
/// Uses a tight low-latency jitter buffer with overflow discard so audio never lags behind video.
/// </summary>
public sealed class RemoteAudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private BufferedWaveProvider? _buffer;
    private WaveOutEvent? _waveOut;
    private bool _isPlaying;
    private bool _disposed;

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
    /// Queues a PCM16 chunk for playback and returns its normalized RMS level (0.0 to 1.0).
    /// </summary>
    public double AddSamplesAndGetLevel(byte[] pcmBytes)
    {
        if (pcmBytes.Length < 2) return 0.0;

        lock (_gate)
        {
            if (!_isPlaying || _buffer is null) return 0.0;
            _buffer.AddSamples(pcmBytes, 0, pcmBytes.Length);
        }

        double sumSq = 0;
        int samples = pcmBytes.Length / 2;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
            double norm = s / 32768.0;
            sumSq += norm * norm;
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
