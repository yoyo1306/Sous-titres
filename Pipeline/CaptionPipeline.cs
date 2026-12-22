using System.Text;
using SousTitresFR.Audio;
using SousTitresFR.Engines;

namespace SousTitresFR.Pipeline;

public sealed record CaptionUpdate(string EnglishText, string FrenchText, bool IsFinal);

public sealed class CaptionPipeline : IDisposable
{
    private const int SampleRate = SystemAudioCapture.TargetSampleRate;
    private const float DeadSilenceRms = 0.0022f;
    private const int PreRollSamples = (int)(SampleRate * 0.30);
    private const int MinBufferSamples = (int)(SampleRate * 0.70);
    private const int MaxBufferSamples = (int)(SampleRate * 11.0);
    private const double ForceCommitSeconds = 6.2;
    private const double PollIntervalMs = 700.0;
    private const double SilenceFinalizeMs = 680.0;
    private const int MinNewSamplesToPoll = (int)(SampleRate * 0.45);

    private readonly SystemAudioCapture _audio;
    private readonly WhisperEngine _whisper;
    private readonly TranslateGemmaEngine _translator;

    private readonly object _audioLock = new();
    private readonly float[] _preRoll = new float[PreRollSamples];
    private int _preRollWritePos;
    private int _preRollCount;

    private readonly List<float> _buffer = new(MaxBufferSamples + SampleRate);
    private float _noiseFloor = 0.004f;
    private bool _hasActivity;
    private DateTime _lastActiveAudioUtc = DateTime.MinValue;
    private int _samplesAtLastPoll;
    private DateTime _lastPollUtc = DateTime.MinValue;

    private string _lastInterimEn = "";
    private string _lastInterimFr = "";
    private int _lastInterimWordCount;
    private DateTime _lastInterimTranslatedUtc = DateTime.MinValue;
    private string _lastCommittedEn = "";

    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private bool _isPaused;
    private bool _filterProfanity;
    private bool _disposed;

    private static readonly System.Text.RegularExpressions.Regex ProfanityRegex = new(
        @"\b(fuck\w*|shit\w*|bitch\w*|asshole\w*|motherfuck\w*|putain|merde|bordel|connard\w*|connasse\w*|encul[eé]\w*|salope\w*|nique\w*|foutre|couille\w*|bite\w*)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public event Action<CaptionUpdate>? CaptionUpdated;
    public event Action<string>? StatusChanged;

    public bool FilterProfanity
    {
        get => _filterProfanity;
        set => _filterProfanity = value;
    }

    private string MaybeFilter(string text) =>
        _filterProfanity ? ProfanityRegex.Replace(text, m => new string('*', Math.Max(3, m.Length))) : text;

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            _audio.IsPaused = value;
            if (value) ResetBuffer();
        }
    }

    public CaptionPipeline(SystemAudioCapture audio, WhisperEngine whisper, TranslateGemmaEngine translator)
    {
        _audio = audio;
        _whisper = whisper;
        _translator = translator;
        _audio.SamplesAvailable += OnSamplesAvailable;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _audio.Start();
        _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
    }

    public void ResetBuffer()
    {
        lock (_audioLock)
        {
            _buffer.Clear();
            _hasActivity = false;
            _samplesAtLastPoll = 0;
        }
        _lastInterimEn = "";
        _lastInterimFr = "";
        _lastInterimWordCount = 0;
        _lastCommittedEn = "";
    }

    private void OnSamplesAvailable(float[] samples, int count)
    {
        if (_isPaused || _disposed || count <= 0) return;

        float sumSq = 0f;
        for (int i = 0; i < count; i++)
        {
            float s = samples[i];
            sumSq += s * s;
        }
        float rms = MathF.Sqrt(sumSq / count);
        var now = DateTime.UtcNow;

        lock (_audioLock)
        {
            // Slowly adapt ambient floor (handles game music / stream hum)
            if (rms < _noiseFloor * 1.6f)
                _noiseFloor = _noiseFloor * 0.96f + rms * 0.04f;
            else
                _noiseFloor = _noiseFloor * 0.997f + rms * 0.003f;

            float adaptiveThreshold = Math.Clamp(_noiseFloor * 2.1f, DeadSilenceRms, 0.022f);
            bool isSound = rms >= Math.Max(DeadSilenceRms, adaptiveThreshold);

            if (isSound)
            {
                if (!_hasActivity)
                {
                    _hasActivity = true;
                    _samplesAtLastPoll = 0;
                    AppendPreRoll();
                }
                _lastActiveAudioUtc = now;
                AppendSamples(samples, count);
            }
            else if (_hasActivity)
            {
                AppendSamples(samples, count);
            }

            WritePreRoll(samples, count);
        }
    }

    private void WritePreRoll(float[] samples, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _preRoll[_preRollWritePos] = samples[i];
            _preRollWritePos = (_preRollWritePos + 1) % PreRollSamples;
            if (_preRollCount < PreRollSamples) _preRollCount++;
        }
    }

    private void AppendPreRoll()
    {
        if (_preRollCount == 0) return;
        int start = (_preRollWritePos - _preRollCount + PreRollSamples) % PreRollSamples;
        for (int i = 0; i < _preRollCount; i++)
            _buffer.Add(_preRoll[(start + i) % PreRollSamples]);
    }

    private void AppendSamples(float[] samples, int count)
    {
        for (int i = 0; i < count; i++)
            _buffer.Add(samples[i]);

        if (_buffer.Count > MaxBufferSamples)
        {
            int drop = _buffer.Count - MaxBufferSamples;
            _buffer.RemoveRange(0, drop);
            _samplesAtLastPoll = Math.Max(0, _samplesAtLastPoll - drop);
        }
    }

    private void TrimBufferFront(int samplesToDrop)
    {
        lock (_audioLock)
        {
            if (samplesToDrop <= 0) return;
            if (samplesToDrop >= _buffer.Count)
            {
                _buffer.Clear();
                _hasActivity = false;
                _samplesAtLastPoll = 0;
            }
            else
            {
                _buffer.RemoveRange(0, samplesToDrop);
                _samplesAtLastPoll = Math.Max(0, _samplesAtLastPoll - samplesToDrop);
            }
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(90, ct);

                if (_isPaused || !_whisper.IsReady || !_translator.IsReady)
                    continue;

                float[]? snapshot = null;
                bool isSilencePause = false;

                lock (_audioLock)
                {
                    if (!_hasActivity || _buffer.Count < MinBufferSamples)
                        continue;

                    var now = DateTime.UtcNow;
                    double silenceMs = (now - _lastActiveAudioUtc).TotalMilliseconds;
                    bool longSilence = silenceMs >= SilenceFinalizeMs;
                    bool enoughNewAudio = (_buffer.Count - _samplesAtLastPoll) >= MinNewSamplesToPoll;
                    bool pollDue = (now - _lastPollUtc).TotalMilliseconds >= PollIntervalMs;

                    if (longSilence)
                    {
                        snapshot = _buffer.ToArray();
                        isSilencePause = true;
                        _lastPollUtc = now;
                        _samplesAtLastPoll = snapshot.Length;
                    }
                    else if (pollDue && enoughNewAudio)
                    {
                        snapshot = _buffer.ToArray();
                        _lastPollUtc = now;
                        _samplesAtLastPoll = snapshot.Length;
                    }
                }

                if (snapshot == null) continue;

                double bufferSec = snapshot.Length / (double)SampleRate;
                var segments = await _whisper.TranscribeSegmentsAsync(snapshot, ct);

                if (segments.Count == 0)
                {
                    if (isSilencePause || bufferSec >= 4.0)
                    {
                        TrimBufferFront(snapshot.Length);
                        _lastInterimEn = "";
                        _lastInterimWordCount = 0;
                    }
                    continue;
                }

                // Decide how many segments are completed & safe to freeze forever
                int commitCount = DetermineCommitCount(segments, bufferSec, isSilencePause);

                if (commitCount > 0)
                {
                    var committedSegs = segments.GetRange(0, commitCount);
                    string committedEn = JoinSegments(committedSegs);
                    committedEn = DeduplicatePrefix(committedEn, _lastCommittedEn);

                    // Keep a 180ms safety margin before End timestamp so the start of the NEXT word is never clipped
                    int trimSamples;
                    if (isSilencePause && commitCount == segments.Count)
                    {
                        trimSamples = snapshot.Length;
                    }
                    else
                    {
                        double endSec = Math.Max(0.25, committedSegs[^1].End.TotalSeconds - 0.18);
                        trimSamples = Math.Min(snapshot.Length, (int)(endSec * SampleRate));
                        // If we have a next segment, never trim past its Start timestamp
                        if (commitCount < segments.Count)
                        {
                            int nextStartSamples = Math.Max(0, (int)((segments[commitCount].Start.TotalSeconds - 0.08) * SampleRate));
                            if (nextStartSamples > SampleRate / 4 && nextStartSamples < trimSamples)
                                trimSamples = nextStartSamples;
                        }
                    }

                    if (trimSamples < SampleRate / 3)
                        trimSamples = Math.Min(snapshot.Length, (int)(snapshot.Length * 0.65));

                    TrimBufferFront(trimSamples);

                    if (!string.IsNullOrWhiteSpace(committedEn))
                    {
                        string detectedLang = committedSegs[^1].Language;
                        bool needsTranslation = ShouldTranslate(detectedLang);

                        string fr;
                        if (!needsTranslation)
                        {
                            fr = committedEn;
                        }
                        else if (string.Equals(committedEn, _lastInterimEn, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(_lastInterimFr))
                        {
                            fr = _lastInterimFr;
                        }
                        else
                        {
                            fr = await _translator.TranslateAsync(committedEn, ct);
                        }

                        _lastCommittedEn = committedEn;
                        _lastInterimEn = "";
                        _lastInterimFr = "";
                        _lastInterimWordCount = 0;

                        if (!string.IsNullOrWhiteSpace(fr))
                        {
                            CaptionUpdated?.Invoke(new CaptionUpdate(MaybeFilter(committedEn), MaybeFilter(fr), IsFinal: true));
                        }
                    }

                    // If there are remaining segments after the committed ones, show them cleanly as live tail
                    if (commitCount < segments.Count)
                    {
                        var tailSegs = segments.GetRange(commitCount, segments.Count - commitCount);
                        string tailEn = JoinSegments(tailSegs);
                        tailEn = DeduplicatePrefix(tailEn, _lastCommittedEn);
                        await EmitCalmInterimAsync(tailEn, tailSegs[^1].Language, ct);
                    }
                }
                else
                {
                    string liveEn = JoinSegments(segments);
                    liveEn = DeduplicatePrefix(liveEn, _lastCommittedEn);
                    await EmitCalmInterimAsync(liveEn, segments[^1].Language, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Erreur pipeline : {ex.Message}");
                await Task.Delay(500, ct);
            }
        }
    }

    private static int DetermineCommitCount(List<WhisperSegment> segments, double bufferSec, bool isSilencePause)
    {
        if (isSilencePause)
            return segments.Count;

        // 1. Find the latest segment ending with sentence punctuation (. ? !)
        //    that isn't still actively being spoken right at the end of the buffer
        int lastSentenceIdx = -1;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            bool endsSentence = EndsWithSentencePunctuation(seg.Text);
            bool hasTrailingMargin = (bufferSec - seg.End.TotalSeconds) >= 0.35 || i < segments.Count - 1;
            if (endsSentence && hasTrailingMargin)
            {
                lastSentenceIdx = i;
            }
        }
        if (lastSentenceIdx >= 0)
            return lastSentenceIdx + 1;

        // 2. If Whisper split into multiple segments and buffer is getting long (> 3.8s),
        //    commit all finished earlier segments so lines stay bite-sized & stable
        if (segments.Count >= 2 && bufferSec >= 3.8)
            return segments.Count - 1;

        // 3. Fast continuous speaker with no pauses/periods: force a clean commit around ~5.2s
        if (bufferSec >= ForceCommitSeconds)
            return segments.Count;

        return 0;
    }

    private bool ShouldTranslate(string detectedLang)
    {
        return _whisper.LanguageMode switch
        {
            Models.CaptionLanguageMode.FrenchDirect => false,
            Models.CaptionLanguageMode.EnglishDirect => false,
            Models.CaptionLanguageMode.EnglishToFrench => true,
            _ => !detectedLang.StartsWith("fr", StringComparison.OrdinalIgnoreCase)
        };
    }

    private async Task EmitCalmInterimAsync(string liveEn, string detectedLang, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(liveEn)) return;

        bool needsTranslation = ShouldTranslate(detectedLang);
        int words = CountWords(liveEn);
        // For direct transcription (no translation), show immediately; for translation wait >= 3 words
        if (needsTranslation && words < 3) return;

        var now = DateTime.UtcNow;
        bool grewEnough = needsTranslation ? (words >= _lastInterimWordCount + 3) : (words >= _lastInterimWordCount + 1);
        bool timeElapsed = (now - _lastInterimTranslatedUtc).TotalMilliseconds >= (needsTranslation ? 1050 : 400);

        if (string.Equals(liveEn, _lastInterimEn, StringComparison.OrdinalIgnoreCase))
            return;
        if (!grewEnough && !timeElapsed)
            return;

        _lastInterimEn = liveEn;
        _lastInterimWordCount = words;
        _lastInterimTranslatedUtc = now;

        var fr = needsTranslation ? await _translator.TranslateAsync(liveEn, ct) : liveEn;
        if (!string.IsNullOrWhiteSpace(fr))
        {
            _lastInterimFr = fr;
            CaptionUpdated?.Invoke(new CaptionUpdate(MaybeFilter(liveEn), MaybeFilter(fr), IsFinal: false));
        }
    }

    private static bool EndsWithSentencePunctuation(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        char c = text.TrimEnd('"', '\'', ')', ']').LastOrDefault();
        return c is '.' or '?' or '!';
    }

    private static string JoinSegments(IEnumerable<WhisperSegment> segs)
    {
        var sb = new StringBuilder();
        foreach (var s in segs)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(s.Text.Trim());
        }
        return sb.ToString().Trim();
    }

    private static int CountWords(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string DeduplicatePrefix(string current, string previous)
    {
        if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(previous))
            return current;

        var prevWords = previous.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var currWords = current.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int maxOverlap = Math.Min(4, Math.Min(prevWords.Length, currWords.Length));

        for (int k = maxOverlap; k >= 1; k--)
        {
            if (k == 1)
            {
                string pw = prevWords[^1].Trim(',', '.', '!', '?');
                string cw = currWords[0].Trim(',', '.', '!', '?');
                if (pw.Length >= 4 && string.Equals(pw, cw, StringComparison.OrdinalIgnoreCase))
                    return string.Join(' ', currWords.Skip(1)).Trim();
                continue;
            }
            bool match = true;
            for (int i = 0; i < k; i++)
            {
                string pw = prevWords[prevWords.Length - k + i].Trim(',', '.', '!', '?');
                string cw = currWords[i].Trim(',', '.', '!', '?');
                if (!string.Equals(pw, cw, StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                return string.Join(' ', currWords.Skip(k)).Trim();
            }
        }
        return current;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _audio.SamplesAvailable -= OnSamplesAvailable;
        _cts?.Cancel();
        try { _workerTask?.Wait(1000); } catch { }
        _cts?.Dispose();
    }
}
