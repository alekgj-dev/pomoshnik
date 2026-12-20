using NAudio.Utils;
using NAudio.Wave;

namespace Pomoshnik;

/// <summary>
/// Records the default microphone as 16 kHz, mono, 16-bit WAV in memory.
/// Supports an optional rolling ~450 ms pre-buffer so recording can start on KeyDown without clipping the first word.
/// </summary>
sealed class Recorder
{
    const int SampleRate = 16000;
    const int PreBufferBytes = 14400; // ~450 ms of 16 kHz mono 16-bit PCM (32,000 bytes/s)

    readonly object _lock = new();
    readonly object _pcmEmitLock = new();
    readonly byte[] _ring = new byte[PreBufferBytes];
    int _ringWritePos;
    int _ringCount;

    WaveInEvent? _waveIn;
    MemoryStream? _buffer;
    WaveFileWriter? _writer;
    TaskCompletionSource? _stopped;
    volatile bool _recording;
    bool _preBuffering;
    int _maxAbsSample;

    /// <summary>True only while actively recording (false during pre-buffer).</summary>
    public bool IsRecording => _recording;

    /// <summary>Normalized peak absolute sample level (0.0..1.0) of the current or most recent recording.</summary>
    public double LastPeakLevel { get; private set; }

    /// <summary>Raw 16 kHz mono 16-bit PCM as it is recorded (buffer, byte count), on NAudio's thread (realtime STT).</summary>
    public event Action<byte[], int>? PcmAvailable;

    /// <summary>
    /// Starts capturing microphone audio into a small ~450 ms rolling ring buffer without entering active recording
    /// mode or firing PcmAvailable. Fails quietly if no microphone is present or already active.
    /// </summary>
    public void BeginPreBuffer()
    {
        lock (_lock)
        {
            if (_recording || _preBuffering || _waveIn != null) return;
            WaveInEvent? waveIn = null;
            try
            {
                if (WaveInEvent.DeviceCount == 0)
                {
                    Logger.Warn("BeginPreBuffer: no microphone found");
                    return;
                }

                var format = new WaveFormat(SampleRate, 16, 1);
                _ringWritePos = 0;
                _ringCount = 0;
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waveIn = CreateWaveIn(format, stopped);
                _stopped = stopped;
                _waveIn = waveIn;
                _preBuffering = true;
                waveIn.StartRecording();
            }
            catch (Exception ex)
            {
                Logger.Warn($"BeginPreBuffer failed: {ex.Message}");
                _waveIn = null;
                _stopped = null;
                _preBuffering = false;
                _ringWritePos = 0;
                _ringCount = 0;
                try { waveIn?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// Atomically promotes an active pre-buffer into full recording mode, writing the pre-buffered audio into the WAV
    /// buffer and emitting it via PcmAvailable. Falls back to Start() if pre-buffering was not running.
    /// </summary>
    public void PromoteToRecording()
    {
        byte[]? preBuffered = null;
        bool needStart = false;

        lock (_pcmEmitLock)
        {
            lock (_lock)
            {
                if (_recording) return;
                if (_preBuffering && _waveIn != null)
                {
                    _maxAbsSample = 0;
                    LastPeakLevel = 0;
                    var format = new WaveFormat(SampleRate, 16, 1);
                    _buffer = new MemoryStream();
                    _writer = new WaveFileWriter(new IgnoreDisposeStream(_buffer), format);
                    preBuffered = DrainRingLocked();
                    if (preBuffered.Length > 0)
                    {
                        _writer.Write(preBuffered, 0, preBuffered.Length);
                        UpdatePeakLocked(preBuffered, preBuffered.Length);
                    }
                    _preBuffering = false;
                    _recording = true;
                }
                else
                {
                    needStart = true;
                }
            }

            if (preBuffered is { Length: > 0 })
                PcmAvailable?.Invoke(preBuffered, preBuffered.Length);
        }

        if (needStart) Start();
    }

    /// <summary>Stops and disposes an unpromoted pre-buffer cleanly in the background without blocking the UI thread.</summary>
    public void CancelPreBuffer()
    {
        WaveInEvent? waveIn;
        TaskCompletionSource? stopped;

        lock (_lock)
        {
            if (!_preBuffering || _recording) return;
            waveIn = _waveIn;
            stopped = _stopped;
            _waveIn = null;
            _stopped = null;
            _preBuffering = false;
            _ringWritePos = 0;
            _ringCount = 0;
        }

        if (waveIn == null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                waveIn.StopRecording();
                if (stopped != null) await Task.WhenAny(stopped.Task, Task.Delay(1500)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn($"CancelPreBuffer failed: {ex.Message}");
            }
            finally
            {
                try { waveIn.Dispose(); } catch { }
            }
        });
    }

    /// <summary>Starts recording. Throws if there is no microphone.</summary>
    public void Start()
    {
        bool promote;
        lock (_lock)
        {
            if (_recording) return;
            promote = _preBuffering && _waveIn != null;
        }
        if (promote)
        {
            PromoteToRecording();
            return;
        }

        lock (_lock)
        {
            if (_recording) return;
            if (WaveInEvent.DeviceCount == 0) throw new InvalidOperationException("No microphone found");

            _maxAbsSample = 0;
            LastPeakLevel = 0;
            var format = new WaveFormat(SampleRate, 16, 1);
            var buffer = new MemoryStream();
            var writer = new WaveFileWriter(new IgnoreDisposeStream(buffer), format);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var waveIn = CreateWaveIn(format, stopped);

            _buffer = buffer;
            _writer = writer;
            _stopped = stopped;
            _waveIn = waveIn;
            _preBuffering = false;
            _recording = true;
            try
            {
                waveIn.StartRecording();
            }
            catch
            {
                _waveIn = null;
                _writer = null;
                _buffer = null;
                _stopped = null;
                _recording = false;
                try { waveIn.Dispose(); } catch { }
                try { writer.Dispose(); } catch { }
                buffer.Dispose();
                throw;
            }
        }
    }

    /// <summary>Stops recording and returns the WAV bytes and the recorded duration. Safe and idempotent if called concurrently.</summary>
    public async Task<(byte[] Wav, TimeSpan Duration)> StopAsync()
    {
        WaveInEvent? waveIn;
        WaveFileWriter? writer;
        MemoryStream? buffer;
        TaskCompletionSource? stopped;

        lock (_lock)
        {
            waveIn = _waveIn;
            writer = _writer;
            buffer = _buffer;
            stopped = _stopped;
            _waveIn = null;
            _writer = null;
            _buffer = null;
            _stopped = null;
            _recording = false;
            _preBuffering = false;
            _ringWritePos = 0;
            _ringCount = 0;
        }

        if (waveIn == null) return (Array.Empty<byte>(), TimeSpan.Zero);

        try
        {
            waveIn.StopRecording();
            if (stopped != null) await Task.WhenAny(stopped.Task, Task.Delay(2000)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error("Stopping recording failed", ex);
        }
        finally
        {
            waveIn.Dispose();
        }

        if (writer == null || buffer == null) return (Array.Empty<byte>(), TimeSpan.Zero);

        var duration = writer.TotalTime;
        writer.Dispose(); // writes the WAV header sizes; the MemoryStream stays open
        var wav = buffer.ToArray();
        buffer.Dispose();
        return (wav, duration);
    }

    WaveInEvent CreateWaveIn(WaveFormat format, TaskCompletionSource stopped)
    {
        var waveIn = new WaveInEvent { WaveFormat = format, BufferMilliseconds = 50 };
        waveIn.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            bool emitPcm = false;
            lock (_pcmEmitLock)
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_waveIn, waveIn)) return;
                    if (_recording && _writer != null)
                    {
                        _writer.Write(e.Buffer, 0, e.BytesRecorded);
                        UpdatePeakLocked(e.Buffer, e.BytesRecorded);
                        emitPcm = true;
                    }
                    else if (_preBuffering)
                    {
                        WriteRingLocked(e.Buffer, e.BytesRecorded);
                    }
                }
                if (emitPcm) PcmAvailable?.Invoke(e.Buffer, e.BytesRecorded);
            }
        };
        waveIn.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Logger.Error("Recording stopped with error", e.Exception);
            stopped.TrySetResult();
        };
        return waveIn;
    }

    void WriteRingLocked(byte[] src, int count)
    {
        count &= ~1; // keep 16-bit sample alignment
        if (count <= 0) return;
        if (count >= PreBufferBytes)
        {
            Buffer.BlockCopy(src, count - PreBufferBytes, _ring, 0, PreBufferBytes);
            _ringWritePos = 0;
            _ringCount = PreBufferBytes;
            return;
        }
        int firstPart = Math.Min(count, PreBufferBytes - _ringWritePos);
        Buffer.BlockCopy(src, 0, _ring, _ringWritePos, firstPart);
        int secondPart = count - firstPart;
        if (secondPart > 0) Buffer.BlockCopy(src, firstPart, _ring, 0, secondPart);
        _ringWritePos = (_ringWritePos + count) % PreBufferBytes;
        _ringCount = Math.Min(PreBufferBytes, _ringCount + count);
    }

    byte[] DrainRingLocked()
    {
        if (_ringCount == 0) return Array.Empty<byte>();
        var snapshot = new byte[_ringCount];
        int start = (_ringWritePos - _ringCount + PreBufferBytes) % PreBufferBytes;
        int firstPart = Math.Min(_ringCount, PreBufferBytes - start);
        Buffer.BlockCopy(_ring, start, snapshot, 0, firstPart);
        int secondPart = _ringCount - firstPart;
        if (secondPart > 0) Buffer.BlockCopy(_ring, 0, snapshot, firstPart, secondPart);
        _ringWritePos = 0;
        _ringCount = 0;
        return snapshot;
    }

    void UpdatePeakLocked(byte[] data, int count)
    {
        for (int i = 0; i + 1 < count; i += 2)
        {
            short sample = (short)(data[i] | (data[i + 1] << 8));
            int abs = sample == short.MinValue ? 32768 : Math.Abs(sample);
            if (abs > _maxAbsSample) _maxAbsSample = abs;
        }
        LastPeakLevel = _maxAbsSample / 32768.0;
    }
}
