using NAudio.Wave;

namespace Cheriva.ParentApp.Services;

/// <summary>
/// Captures the parent's local microphone (24 kHz, 16-bit mono PCM) for one-way push-to-talk voice to the child laptop,
/// with optional software gain amplification (1.0x normal up to 4.0x boosted) and soft limiting to prevent harsh clipping.
/// </summary>
public sealed class ParentMicCaptureService : IDisposable
{
    private readonly object _gate = new();
    private WaveInEvent? _waveIn;
    private float _gain = 1.0f;
    private bool _disposed;

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 1.0f, 4.0f));
    }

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
        float gain = Gain;

        if (gain <= 1.001f)
        {
            Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        }
        else
        {
            int samples = e.BytesRecorded / 2;
            for (int i = 0; i < samples; i++)
            {
                short raw = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
                double scaled = (raw / 32768.0) * gain;
                // Smooth soft-limiter above 0.85 so amplified speech stays clear without crackling
                if (Math.Abs(scaled) > 0.85)
                {
                    double sign = Math.Sign(scaled);
                    double excess = Math.Abs(scaled) - 0.85;
                    scaled = sign * (0.85 + 0.15 * Math.Tanh(excess / 0.15));
                }
                int sampleInt = (int)Math.Clamp(Math.Round(scaled * 32767.0), short.MinValue, short.MaxValue);
                copy[i * 2] = (byte)(sampleInt & 0xFF);
                copy[i * 2 + 1] = (byte)((sampleInt >> 8) & 0xFF);
            }
        }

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
