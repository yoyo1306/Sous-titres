using System.IO;
using System.Text.RegularExpressions;
using SousTitresFR.Models;
using Whisper.net;

namespace SousTitresFR.Engines;

public sealed record WhisperSegment(TimeSpan Start, TimeSpan End, string Text, string Language);

public sealed class WhisperEngine : IDisposable
{
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private string _customGlossary = "";
    private CaptionLanguageMode _languageMode = CaptionLanguageMode.AutoToFrench;

    private static readonly Regex StageDirectionRegex = new(@"\[[^\]]*\]|\([^\)]*\)|\*[^\*]*\*|♪+|🎵+", RegexOptions.Compiled);
    private static readonly Regex LeadingDashRegex = new(@"^\s*[-–—]+\s*", RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex RepeatLoopRegex = new(@"(\b\w+(?:\s+\w+){0,4}\b)(?:\s*[,;.!?]?\s*\1){2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> Hallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you.",
        "thank you",
        "thank you!",
        "thanks for watching.",
        "thanks for watching!",
        "thank you for watching.",
        "thank you for watching!",
        "please subscribe.",
        "subscribe.",
        "merci.",
        "merci d'avoir regardé.",
        "merci d'avoir regardé cette vidéo.",
        "sous-titres réalisés par la communauté d'amara.org",
        "you",
        "you.",
        "bye.",
        "bye-bye.",
        "mbc",
        "...",
        "subtitles by the amara.org community",
        "amara.org"
    };

    public bool IsReady => _processor != null;
    public CaptionLanguageMode LanguageMode => _languageMode;

    public async Task InitializeAsync(
        string modelPath,
        string customGlossary = "",
        CaptionLanguageMode languageMode = CaptionLanguageMode.AutoToFrench,
        CancellationToken ct = default)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Modèle Whisper introuvable.", modelPath);

        _customGlossary = customGlossary;
        _languageMode = languageMode;

        await Task.Run(() =>
        {
            _factory = WhisperFactory.FromPath(modelPath);
            RebuildProcessor();
        }, ct);
    }

    public void SetLanguageMode(CaptionLanguageMode mode)
    {
        if (_languageMode == mode) return;
        _languageMode = mode;
        if (_factory != null)
        {
            _semaphore.Wait();
            try { RebuildProcessor(); }
            finally { _semaphore.Release(); }
        }
    }

    public void UpdateGlossary(string glossary)
    {
        _customGlossary = glossary;
        if (_factory != null)
        {
            _semaphore.Wait();
            try { RebuildProcessor(); }
            finally { _semaphore.Release(); }
        }
    }

    private void RebuildProcessor()
    {
        _processor?.Dispose();
        var builder = _factory!.CreateBuilder()
            .WithThreads(Math.Min(6, Environment.ProcessorCount))
            .WithNoContext()
            .WithTemperature(0.0f);

        builder = _languageMode switch
        {
            CaptionLanguageMode.EnglishToFrench or CaptionLanguageMode.EnglishDirect => builder.WithLanguage("en"),
            CaptionLanguageMode.FrenchDirect => builder.WithLanguage("fr"),
            _ => builder.WithLanguageDetection()
        };

        if (!string.IsNullOrWhiteSpace(_customGlossary))
        {
            builder = builder.WithPrompt(_customGlossary.Trim());
        }

        _processor = builder.Build();
    }

    public async Task<string> TranscribeAsync(float[] audio16kMono, CancellationToken ct = default)
    {
        var segs = await TranscribeSegmentsAsync(audio16kMono, ct);
        return string.Join(" ", segs.Select(s => s.Text)).Trim();
    }

    public async Task<List<WhisperSegment>> TranscribeSegmentsAsync(float[] audio16kMono, CancellationToken ct = default)
    {
        var results = new List<WhisperSegment>();
        if (_processor == null || audio16kMono.Length < 3200)
            return results;

        await _semaphore.WaitAsync(ct);
        try
        {
            await foreach (var segment in _processor.ProcessAsync(audio16kMono, ct))
            {
                if (segment.NoSpeechProbability > 0.60f)
                    continue;

                var cleaned = CleanTranscript(segment.Text);
                if (!string.IsNullOrEmpty(cleaned))
                {
                    string lang = !string.IsNullOrWhiteSpace(segment.Language)
                        ? segment.Language
                        : (_languageMode == CaptionLanguageMode.FrenchDirect ? "fr" : "en");
                    results.Add(new WhisperSegment(segment.Start, segment.End, cleaned, lang));
                }
            }
            return results;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private static string CleanTranscript(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = StageDirectionRegex.Replace(raw, " ");
        cleaned = LeadingDashRegex.Replace(cleaned, "");
        cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();

        if (cleaned.Length < 2) return string.Empty;
        if (Hallucinations.Contains(cleaned)) return string.Empty;
        if (RepeatLoopRegex.IsMatch(cleaned)) return string.Empty;
        return cleaned;
    }

    public void Dispose()
    {
        _processor?.Dispose();
        _factory?.Dispose();
        _semaphore.Dispose();
    }
}
