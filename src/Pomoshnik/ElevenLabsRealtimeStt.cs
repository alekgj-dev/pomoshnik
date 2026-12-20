using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Pomoshnik;

/// <summary>
/// ElevenLabs realtime speech-to-text (Scribe realtime) over a WebSocket, streamed while he holds the key, so the
/// transcript is ready right after release. Any problem (connect, auth, quota, timeout) makes FinishAsync return
/// null and the caller falls back to the batch request with the recorded WAV (ElevenLabsStt).
///
/// Protocol (elevenlabs.io/docs, API reference "Realtime speech to text"):
///   wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id=scribe_v2_realtime&amp;language_code=mk
///       &amp;audio_format=pcm_16000&amp;commit_strategy=manual        header xi-api-key: &lt;key&gt;
///   → {"message_type":"input_audio_chunk","audio_base_64":"…","commit":false,"sample_rate":16000}
///   → the same with "audio_base_64":"" and "commit":true at the end
///   ← session_started, partial_transcript {text}, committed_transcript {text}; errors carry message_type
///     auth_error, quota_exceeded, rate_limited, input_error, invalid_request, … and an "error" string.
/// UNTESTED against the live service (no key on the development machine); see ARCHITECTURE.md.
/// </summary>
sealed class ElevenLabsRealtimeStt : IAsyncDisposable
{
    const int SampleRate = 16000;
    const int MinChunkBytes = SampleRate * 2 / 10; // 100 ms of 16-bit mono (the docs recommend 0.1–1 s chunks)
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    static readonly TimeSpan CommitTimeout = TimeSpan.FromSeconds(4);

    readonly ClientWebSocket _socket = new();
    readonly Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    readonly CancellationTokenSource _cancel = new();
    readonly List<string> _committed = new();
    readonly object _lock = new();
    readonly Task _sender;
    readonly Task _receiver;
    TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    TaskCompletionSource<bool> _finalCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _commitsBeforeFinal = -1;
    volatile string? _error;

    public static string Endpoint(string model, string language) =>
        $"wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id={Uri.EscapeDataString(model)}" +
        $"&language_code={Uri.EscapeDataString(language)}&audio_format=pcm_16000&commit_strategy=manual";

    ElevenLabsRealtimeStt(string key, string model, string language)
    {
        _socket.Options.SetRequestHeader("xi-api-key", key);
        var uri = new Uri(Endpoint(model, language));
        var connect = ConnectAsync(uri);
        _sender = SendLoopAsync(connect);
        _receiver = ReceiveLoopAsync(connect);
    }

    /// <summary>Opens the connection in the background and returns at once; audio is buffered until it is open.</summary>
    public static ElevenLabsRealtimeStt Start(string key, string model, string language) => new(key, model, language);

    /// <summary>16 kHz 16-bit mono PCM from the recorder (any thread).</summary>
    public void AddAudio(byte[] pcm, int count)
    {
        if (count <= 0 || _error != null) return;
        var copy = new byte[count];
        Buffer.BlockCopy(pcm, 0, copy, 0, count);
        _audio.Writer.TryWrite(copy);
    }

    public string? Error => _error;

    /// <summary>
    /// Sends the rest of the audio and a commit, then waits for the final committed transcript.
    /// Returns the transcript ("" if nothing was said), or null on any error or timeout (use the batch request then).
    /// </summary>
    public async Task<string?> FinishAsync(CancellationToken cancel)
    {
        _audio.Writer.TryComplete();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(ConnectTimeout + CommitTimeout);
            await _sender.WaitAsync(timeout.Token);
            if (_error != null) return null;
            await _finalCommit.Task.WaitAsync(timeout.Token);
            if (_error != null) return null;
            lock (_lock) return string.Join(" ", _committed.Where(t => t.Length > 0)).Trim();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            _error ??= "timeout waiting for the committed transcript";
            Logger.Warn("Realtime STT: " + _error);
            return null;
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            _error ??= ex.Message;
            return null;
        }
    }

    async Task ConnectAsync(Uri uri)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
            timeout.CancelAfter(ConnectTimeout);
            await _socket.ConnectAsync(uri, timeout.Token);
            _connected.TrySetResult();
        }
        catch (Exception ex)
        {
            Fail($"connect failed: {ex.GetType().Name}: {ex.Message}");
            _connected.TrySetResult();
        }
    }

    async Task SendLoopAsync(Task connect)
    {
        await connect;
        if (_error != null) return;
        try
        {
            var pending = new MemoryStream();
            await foreach (var chunk in _audio.Reader.ReadAllAsync(_cancel.Token))
            {
                pending.Write(chunk);
                if (pending.Length >= MinChunkBytes)
                {
                    await SendChunkAsync(pending.ToArray(), commit: false);
                    pending.SetLength(0);
                }
                if (_error != null) return;
            }
            if (pending.Length > 0) await SendChunkAsync(pending.ToArray(), commit: false);
            lock (_lock) _commitsBeforeFinal = _committed.Count;
            await SendChunkAsync(Array.Empty<byte>(), commit: true);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException)
        {
            Fail($"send failed: {ex.Message}");
        }
    }

    Task SendChunkAsync(byte[] pcm, bool commit)
    {
        var message = new JsonObject
        {
            ["message_type"] = "input_audio_chunk",
            ["audio_base_64"] = Convert.ToBase64String(pcm),
            ["commit"] = commit,
            ["sample_rate"] = SampleRate,
        };
        return _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, _cancel.Token);
    }

    async Task ReceiveLoopAsync(Task connect)
    {
        await connect;
        if (_error != null) return;
        var buffer = new byte[16 * 1024];
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await _socket.ReceiveAsync(buffer, _cancel.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        Fail($"closed by server: {_socket.CloseStatus} {_socket.CloseStatusDescription}");
                        return;
                    }
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                Handle(message.ToArray());
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException)
        {
            if (!_cancel.IsCancellationRequested) Fail($"receive failed: {ex.Message}");
        }
    }

    void Handle(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("message_type", out var t) ? t.GetString() ?? "" : "";
        switch (type)
        {
            case "session_started":
                Logger.Info("Realtime STT session started");
                break;
            case "partial_transcript":
                break;
            case "committed_transcript":
                var text = root.TryGetProperty("text", out var tx) ? (tx.GetString() ?? "").Trim() : "";
                lock (_lock)
                {
                    _committed.Add(text);
                    if (_commitsBeforeFinal >= 0 && _committed.Count > _commitsBeforeFinal) _finalCommit.TrySetResult(true);
                }
                break;
            case "committed_transcript_with_timestamps":
                break;
            default:
                if (root.TryGetProperty("error", out var error) || type.Contains("error") || type.Contains("exceeded") || type.Contains("limited"))
                {
                    // "insufficient_audio_activity" after the final commit just means he said nothing.
                    if (type == "insufficient_audio_activity" && _commitsBeforeFinal >= 0)
                    {
                        lock (_lock) _committed.Add("");
                        _finalCommit.TrySetResult(true);
                        break;
                    }
                    Fail($"{type}: {(error.ValueKind == JsonValueKind.String ? error.GetString() : "")}");
                }
                break;
        }
    }

    void Fail(string reason)
    {
        if (_error != null) return;
        _error = reason;
        Logger.Warn("Realtime STT: " + reason);
        _audio.Writer.TryComplete();
        _finalCommit.TrySetResult(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cancel.Cancel();
        _audio.Writer.TryComplete();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", close.Token);
            }
        }
        catch { }
        _socket.Dispose();
        _cancel.Dispose();
    }

    /// <summary>
    /// Hidden test hook --test-stt-realtime &lt;wav&gt;: streams a 16 kHz mono 16-bit WAV in real time, prints the transcript
    /// and how long after the end of the audio it was ready (then the batch request for comparison).
    /// </summary>
    public static int TestFile(string wavFile)
    {
        if (!File.Exists(wavFile)) { Console.WriteLine("Usage: Pomoshnik.exe --test-stt-realtime <wavfile>"); return 1; }
        var settings = Settings.Load();
        var key = settings.GetElevenLabsKey();
        if (key == null) { Console.WriteLine(ElevenLabsStt.NoKeyLine); return 1; }
        using var reader = new NAudio.Wave.WaveFileReader(wavFile);
        if (reader.WaveFormat.SampleRate != SampleRate || reader.WaveFormat.Channels != 1 || reader.WaveFormat.BitsPerSample != 16)
        {
            Console.WriteLine($"Need 16 kHz mono 16-bit PCM, got {reader.WaveFormat}");
            return 1;
        }
        var started = DateTime.Now;
        var stt = Start(key, settings.SttRealtimeModel, settings.SttLanguage);
        var chunk = new byte[SampleRate * 2 / 20]; // 50 ms, like the recorder
        int read;
        while ((read = reader.Read(chunk, 0, chunk.Length)) > 0)
        {
            stt.AddAudio(chunk, read);
            Thread.Sleep(50);
        }
        var audioEnd = DateTime.Now;
        var text = stt.FinishAsync(CancellationToken.None).GetAwaiter().GetResult();
        var ready = DateTime.Now;
        stt.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine(text != null
            ? $"realtime: \"{text}\" (ready {(ready - audioEnd).TotalMilliseconds:0} ms after the audio ended, {(ready - started).TotalSeconds:0.0} s in all)"
            : $"realtime failed: {stt.Error}");

        var batchStart = DateTime.Now;
        try
        {
            var batch = ElevenLabsStt.TranscribeAsync(File.ReadAllBytes(wavFile), key, settings.SttModel, settings.SttLanguage, CancellationToken.None)
                .GetAwaiter().GetResult();
            Console.WriteLine($"batch:    \"{batch}\" ({(DateTime.Now - batchStart).TotalMilliseconds:0} ms)");
        }
        catch (ElevenLabsStt.SttException ex)
        {
            Console.WriteLine($"batch failed: {ex.Message}");
        }
        return text != null ? 0 : 1;
    }
}
