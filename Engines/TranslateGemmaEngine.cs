using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SousTitresFR.Native;

namespace SousTitresFR.Engines;

public sealed class TranslateGemmaEngine : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private ChildProcessJob? _job;
    private Process? _serverProcess;
    private int _port;
    private bool _disposed;

    public bool IsReady { get; private set; }

    private const string PromptHeader =
        "<start_of_turn>user\n" +
        "You are a professional English (en) to French (fr) live subtitle translator for streams, movies, and gaming. " +
        "Translate accurately into natural, concise spoken French. " +
        "Preserve proper nouns, usernames, brands, acronyms (like NYPD, FBI, RTX), games, and streaming terms (like subs, gifted subs, chat, stream). " +
        "Translate idioms, slang, and profanity faithfully and naturally without censoring or softening them, and never invent words that are not in the source. " +
        "Produce only the French translation, without any explanations or commentary.\n\n" +
        "Please translate the following English text into French:\n";

    public async Task InitializeAsync(string llamaServerPath, string modelPath, Action<string>? onStatus = null, CancellationToken ct = default)
    {
        if (!File.Exists(llamaServerPath))
            throw new FileNotFoundException("llama-server.exe introuvable.", llamaServerPath);
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Modèle TranslateGemma introuvable.", modelPath);

        _port = FindFreePort();
        _job = new ChildProcessJob();

        var workDir = Path.GetDirectoryName(llamaServerPath)!;
        var args = $"-m \"{modelPath}\" -ngl 99 -c 2048 -np 1 --port {_port} --host 127.0.0.1 --no-webui --flash-attn on";

        var psi = new ProcessStartInfo
        {
            FileName = llamaServerPath,
            Arguments = args,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        _serverProcess = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de démarrer llama-server.exe.");
        _job.AddProcess(_serverProcess);

        onStatus?.Invoke("Chargement de TranslateGemma 4B sur le GPU...");

        var deadline = DateTime.UtcNow.AddSeconds(35);
        bool healthy = false;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (_serverProcess.HasExited)
                throw new InvalidOperationException($"llama-server s'est arrêté prématurément (code {_serverProcess.ExitCode}).");

            try
            {
                using var resp = await _http.GetAsync($"http://127.0.0.1:{_port}/health", ct);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    if (body.Contains("ok", StringComparison.OrdinalIgnoreCase))
                    {
                        healthy = true;
                        break;
                    }
                }
            }
            catch
            {
                // Still booting
            }
            await Task.Delay(250, ct);
        }

        if (!healthy)
            throw new TimeoutException("Le serveur TranslateGemma n'a pas répondu à temps.");

        onStatus?.Invoke("Préchauffage GPU Vulkan...");
        await TranslateRawAsync("Hello.", ct);
        IsReady = true;
    }

    public async Task<string> TranslateAsync(string englishText, CancellationToken ct = default)
    {
        if (!IsReady || string.IsNullOrWhiteSpace(englishText))
            return string.Empty;

        await _semaphore.WaitAsync(ct);
        try
        {
            return await TranslateRawAsync(englishText.Trim(), ct);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<string> TranslateRawAsync(string englishText, CancellationToken ct)
    {
        var prompt = $"{PromptHeader}{englishText}<end_of_turn>\n<start_of_turn>model\n";

        var reqObj = new CompletionRequest
        {
            Prompt = prompt,
            NPredict = 160,
            Temperature = 0.1,
            CachePrompt = true,
            Stop = ["<end_of_turn>", "\n\n"]
        };

        var json = JsonSerializer.Serialize(reqObj);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync($"http://127.0.0.1:{_port}/completion", content, ct);
        resp.EnsureSuccessStatusCode();

        var respJson = await resp.Content.ReadAsStringAsync(ct);
        var parsed = JsonSerializer.Deserialize<CompletionResponse>(respJson);
        var result = parsed?.Content?.Trim() ?? string.Empty;

        // Strip accidental single-line wraps or surrounding quotes if source wasn't quoted
        result = result.Replace("\r\n", " ").Replace("\n", " ").Trim();
        if (result.Length >= 2 && result.StartsWith('"') && result.EndsWith('"') && !englishText.StartsWith('"'))
        {
            result = result[1..^1].Trim();
        }
        return result;
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsReady = false;

        try
        {
            if (_serverProcess is { HasExited: false })
            {
                _serverProcess.Kill(entireProcessTree: true);
            }
        }
        catch { }

        _serverProcess?.Dispose();
        _job?.Dispose();
        _http.Dispose();
        _semaphore.Dispose();
    }

    private sealed class CompletionRequest
    {
        [JsonPropertyName("prompt")]
        public string Prompt { get; set; } = "";

        [JsonPropertyName("n_predict")]
        public int NPredict { get; set; } = 160;

        [JsonPropertyName("temperature")]
        public double Temperature { get; set; } = 0.1;

        [JsonPropertyName("cache_prompt")]
        public bool CachePrompt { get; set; } = true;

        [JsonPropertyName("stop")]
        public string[] Stop { get; set; } = [];
    }

    private sealed class CompletionResponse
    {
        [JsonPropertyName("content")]
        public string? Content { get; set; }
    }
}
