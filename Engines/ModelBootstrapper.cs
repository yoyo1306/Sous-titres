using System.IO;
using System.IO.Compression;
using System.Net.Http;
using SousTitresFR.Models;

namespace SousTitresFR.Engines;

public static class ModelBootstrapper
{
    private const string LlamaVulkanUrl =
        "https://github.com/ggml-org/llama.cpp/releases/download/b12728/llama-b12728-bin-win-vulkan-x64.zip";
    private const string WhisperModelUrl =
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin";
    private const string TranslateModelUrl =
        "https://huggingface.co/bullerwins/translategemma-4b-it-GGUF/resolve/main/translategemma-4b-it-Q4_K_M.gguf";

    public static bool AreAllAssetsPresent() =>
        File.Exists(AppSettings.LlamaServerPath) &&
        File.Exists(AppSettings.WhisperModelPath) &&
        File.Exists(AppSettings.TranslateModelPath);

    public static async Task EnsureAssetsAsync(Action<string> reportProgress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppSettings.RuntimeDir);
        Directory.CreateDirectory(AppSettings.ModelsDir);

        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SousTitresFR/1.0");

        if (!File.Exists(AppSettings.LlamaServerPath))
        {
            reportProgress("Téléchargement du moteur GPU (llama.cpp Vulkan)...");
            var zipPath = Path.Combine(AppSettings.BaseDir, "llama-vulkan.zip");
            await DownloadFileAsync(http, LlamaVulkanUrl, zipPath, "Moteur GPU", reportProgress, ct);
            ZipFile.ExtractToDirectory(zipPath, AppSettings.RuntimeDir, overwriteFiles: true);
            File.Delete(zipPath);

            var nested = Directory.GetFiles(AppSettings.RuntimeDir, "llama-server.exe", SearchOption.AllDirectories)
                .FirstOrDefault();
            if (nested != null && Path.GetDirectoryName(nested) != AppSettings.RuntimeDir)
            {
                var srcDir = Path.GetDirectoryName(nested)!;
                foreach (var f in Directory.GetFiles(srcDir))
                {
                    File.Move(f, Path.Combine(AppSettings.RuntimeDir, Path.GetFileName(f)), overwrite: true);
                }
            }
        }

        if (!File.Exists(AppSettings.WhisperModelPath))
        {
            await DownloadFileAsync(http, WhisperModelUrl, AppSettings.WhisperModelPath, "Whisper large-v3-turbo", reportProgress, ct);
        }

        if (!File.Exists(AppSettings.TranslateModelPath))
        {
            await DownloadFileAsync(http, TranslateModelUrl, AppSettings.TranslateModelPath, "TranslateGemma 4B", reportProgress, ct);
        }
    }

    private static async Task DownloadFileAsync(
        HttpClient http, string url, string destPath, string label, Action<string> reportProgress, CancellationToken ct)
    {
        var tempPath = destPath + ".part";
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, true);

        var buffer = new byte[1024 * 128];
        long readTotal = 0;
        var lastReport = DateTime.UtcNow;

        while (true)
        {
            int n = await src.ReadAsync(buffer, ct);
            if (n <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            readTotal += n;

            if ((DateTime.UtcNow - lastReport).TotalMilliseconds >= 250)
            {
                lastReport = DateTime.UtcNow;
                if (total > 0)
                {
                    double pct = readTotal * 100.0 / total;
                    reportProgress($"Téléchargement {label} ({pct:0} %)...");
                }
                else
                {
                    reportProgress($"Téléchargement {label} ({readTotal / (1024 * 1024)} Mo)...");
                }
            }
        }

        await dst.FlushAsync(ct);
        dst.Close();
        File.Move(tempPath, destPath, overwrite: true);
    }
}
