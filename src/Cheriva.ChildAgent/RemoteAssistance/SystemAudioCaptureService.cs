using NAudio.Wave;

namespace Cheriva.ChildAgent.RemoteAssistance;

/// <summary>
/// Captures desktop playback audio (WASAPI loopback) and downmixes/resamples it to
/// lightweight 24 kHz, 16-bit mono PCM chunks for low-latency remote screen viewing.
/// </summary>
public sealed class SystemAudioCaptureService : IDisposable
{
    public const int TargetSampleRate = 24000;
    private const int ChunkBytes = TargetSampleRate * 2 / 20; // 50 ms of 16-bit mono PCM (2400 bytes)

    private readonly object _gate = new();
    private readonly MemoryStream _accumulator = new(ChunkBytes * 2);
    private WasapiLoopbackCapture? _capture;
    private bool _disposed;

    public event Action<byte[]>? AudioChunkCaptured;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _capture is not null) return;

            try
            {
                _accumulator.SetLength(0);
                var capture = new WasapiLoopbackCapture();
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += (_, _) => { };
                capture.StartRecording();
                _capture = capture;
            }
            catch
            {
                StopInternal();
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
        if (_capture is not null)
        {
            try { _capture.DataAvailable -= OnDataAvailable; } catch { }
            try { _capture.StopRecording(); } catch { }
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }
        _accumulator.SetLength(0);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        WaveFormat? fmt;
        lock (_gate)
        {
            fmt = _capture?.WaveFormat;
        }
        if (fmt is null) return;

        try
        {
            byte[] pcm24k = ConvertTo24kMonoPcm16(e.Buffer, e.BytesRecorded, fmt);
            if (pcm24k.Length == 0) return;

            List<byte[]>? readyChunks = null;
            lock (_gate)
            {
                if (_capture is null) return;
                _accumulator.Write(pcm24k, 0, pcm24k.Length);

                if (_accumulator.Length >= ChunkBytes)
                {
                    byte[] all = _accumulator.GetBuffer();
                    int total = (int)_accumulator.Length;
                    int offset = 0;
                    readyChunks = new List<byte[]>();

                    while (total - offset >= ChunkBytes)
                    {
                        byte[] chunk = new byte[ChunkBytes];
                        Buffer.BlockCopy(all, offset, chunk, 0, ChunkBytes);
                        readyChunks.Add(chunk);
                        offset += ChunkBytes;
                    }

                    int remaining = total - offset;
                    if (remaining > 0)
                        Buffer.BlockCopy(all, offset, all, 0, remaining);
                    _accumulator.SetLength(remaining);
                }
            }

            if (readyChunks is not null)
            {
                foreach (byte[] chunk in readyChunks)
                    AudioChunkCaptured?.Invoke(chunk);
            }
        }
        catch { }
    }

    private static byte[] ConvertTo24kMonoPcm16(byte[] buffer, int bytesRecorded, WaveFormat fmt)
    {
        int channels = Math.Max(1, fmt.Channels);
        int srcRate = Math.Max(8000, fmt.SampleRate);
        int bytesPerSample = Math.Max(1, fmt.BitsPerSample / 8);
        int frameBytes = bytesPerSample * channels;
        int srcFrames = bytesRecorded / frameBytes;
        if (srcFrames <= 0) return [];

        // Downmix to mono float [-1, 1]
        float[] mono = new float[srcFrames];
        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32);

        for (int i = 0; i < srcFrames; i++)
        {
            float sum = 0f;
            int baseOff = i * frameBytes;
            for (int c = 0; c < channels; c++)
            {
                int off = baseOff + c * bytesPerSample;
                if (isFloat && bytesPerSample == 4)
                    sum += BitConverter.ToSingle(buffer, off);
                else if (bytesPerSample == 2)
                    sum += BitConverter.ToInt16(buffer, off) / 32768f;
                else if (bytesPerSample == 4)
                    sum += BitConverter.ToInt32(buffer, off) / 2147483648f;
            }
            mono[i] = sum / channels;
        }

        // Linear resample to 24 kHz and convert to 16-bit PCM
        int dstFrames = Math.Max(1, (int)Math.Round(srcFrames * (TargetSampleRate / (double)srcRate)));
        byte[] output = new byte[dstFrames * 2];
        double ratio = srcFrames / (double)dstFrames;

        for (int i = 0; i < dstFrames; i++)
        {
            double srcPos = i * ratio;
            int idx0 = Math.Min((int)srcPos, srcFrames - 1);
            int idx1 = Math.Min(idx0 + 1, srcFrames - 1);
            double frac = srcPos - idx0;
            double sample = mono[idx0] * (1.0 - frac) + mono[idx1] * frac;
            short s16 = (short)Math.Clamp(Math.Round(sample * 32767.0), short.MinValue, short.MaxValue);
            output[i * 2] = (byte)(s16 & 0xFF);
            output[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }

        return output;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopInternal();
            _accumulator.Dispose();
        }
    }
}
