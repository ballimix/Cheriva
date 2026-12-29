using NAudio.Wave;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Plays incoming 24 kHz, 16-bit mono PCM voice audio spoken by the parent
/// through the child laptop's speakers, and tracks active speech playback
/// so the child's microphone can suppress acoustic echo back to the parent.
/// </summary>
public sealed class ParentVoicePlayer : IDisposable
{
    private const double VoiceActivityRmsThreshold = 0.008;
    private static readonly long EchoHangoverTicks = TimeSpan.FromMilliseconds(450).Ticks;

    private readonly object _gate = new();
    private BufferedWaveProvider? _buffer;
    private WaveOutEvent? _waveOut;
    private volatile bool _isPlaying;
    private long _lastVoiceActivityTicks;
    private bool _disposed;

    /// <summary>
    /// True while parent voice audio is actively playing (or within a short 450 ms hangover
    /// window to cover speaker-to-mic acoustic travel and room reverb).
    /// </summary>
    public bool IsActivelyPlayingVoice =>
        _isPlaying && (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastVoiceActivityTicks)) < EchoHangoverTicks;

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

    public void AddSamples(byte[] pcmBytes)
    {
        if (pcmBytes.Length < 2) return;

        // Detect whether this incoming parent voice chunk contains audible energy
        int samples = pcmBytes.Length / 2;
        double sumSq = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(pcmBytes[i * 2] | (pcmBytes[i * 2 + 1] << 8));
            double norm = s / 32768.0;
            sumSq += norm * norm;
        }
        double rms = Math.Sqrt(sumSq / samples);
        if (rms >= VoiceActivityRmsThreshold)
        {
            Interlocked.Exchange(ref _lastVoiceActivityTicks, DateTime.UtcNow.Ticks);
        }

        lock (_gate)
        {
            if (!_isPlaying || _buffer is null) return;
            _buffer.AddSamples(pcmBytes, 0, pcmBytes.Length);
        }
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
        Interlocked.Exchange(ref _lastVoiceActivityTicks, 0);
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
