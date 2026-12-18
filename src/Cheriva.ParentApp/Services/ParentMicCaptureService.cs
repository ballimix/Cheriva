using NAudio.Wave;

namespace Cheriva.ParentApp.Services;

/// <summary>
/// Captures the parent's local microphone (24 kHz, 16-bit mono PCM) for one-way push-to-talk voice to the child laptop.
/// </summary>
public sealed class ParentMicCaptureService : IDisposable
{
    private readonly object _gate = new();
    private WaveInEvent? _waveIn;
    private bool _disposed;

    public bool IsCapturing
    {
        get { lock (_gate) return _waveIn is not null; }
    }

    public event Action<byte[]>? AudioCaptured;

    public bool TryStart(out string? error)
    {
        lock (_gate)
        {
            error = null;
            if (_disposed)
            {
                error = "Microphone service is closed.";
                return false;
            }
            if (_waveIn is not null)
                return true;

            if (WaveInEvent.DeviceCount <= 0)
            {
                error = "No microphone detected on this PC.";
                return false;
            }

            try
            {
                var waveIn = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(24000, 16, 1),
                    BufferMilliseconds = 50
                };
                waveIn.DataAvailable += OnDataAvailable;
                waveIn.StartRecording();
                _waveIn = waveIn;
                return true;
            }
            catch (Exception ex)
            {
                StopInternal();
                error = $"Microphone unavailable: {ex.Message}";
                return false;
            }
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
        if (_waveIn is not null)
        {
            try { _waveIn.DataAvailable -= OnDataAvailable; } catch { }
            try { _waveIn.StopRecording(); } catch { }
            try { _waveIn.Dispose(); } catch { }
            _waveIn = null;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        byte[] copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        AudioCaptured?.Invoke(copy);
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
