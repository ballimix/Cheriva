using NAudio.Wave;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Plays incoming 24 kHz, 16-bit mono PCM voice audio spoken by the parent
/// through the child laptop's speakers.
/// </summary>
public sealed class ParentVoicePlayer : IDisposable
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

    public void AddSamples(byte[] pcmBytes)
    {
        if (pcmBytes.Length == 0) return;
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
