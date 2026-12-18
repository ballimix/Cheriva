using NAudio.Wave;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Captures the child PC's microphone (24 kHz, 16-bit mono PCM) ONLY after explicit user consent.
/// </summary>
public sealed class ChildMicCaptureService : IDisposable
{
    private readonly object _gate = new();
    private WaveInEvent? _waveIn;
    private bool _disposed;

    public static bool HasMicrophone => WaveInEvent.DeviceCount > 0;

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
                error = "Child microphone service is closed.";
                return false;
            }
            if (_waveIn is not null)
                return true;

            if (WaveInEvent.DeviceCount <= 0)
            {
                error = "No microphone detected on child PC.";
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
                waveIn.RecordingStopped += (_, _) => { };
                waveIn.StartRecording();
                _waveIn = waveIn;
                return true;
            }
            catch (Exception ex)
            {
                StopInternal();
                error = $"Child microphone is not reachable: {ex.Message}";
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
