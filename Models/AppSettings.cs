using System.IO;
using System.Text.Json;

namespace SousTitresFR.Models;

public enum CaptionPositionMode
{
    Top,
    Bottom,
    Floating
}

public enum CaptionTheme
{
    Dark,
    Light,
    System
}

public enum CaptionLanguageMode
{
    AutoToFrench,
    EnglishToFrench,
    FrenchDirect,
    EnglishDirect
}

public enum CaptionStylePreset
{
    Default,
    Light,
    Dark,
    WhiteOnBlack,
    LargeText
}

public sealed class AppSettings
{
    public CaptionPositionMode PositionMode { get; set; } = CaptionPositionMode.Floating;
    public CaptionTheme Theme { get; set; } = CaptionTheme.System;
    public CaptionStylePreset StylePreset { get; set; } = CaptionStylePreset.Default;
    public CaptionLanguageMode LanguageMode { get; set; } = CaptionLanguageMode.AutoToFrench;
    public bool IncludeSystemAudio { get; set; } = true;
    public bool IncludeMicrophone { get; set; } = false;
    public bool FilterProfanity { get; set; } = false;
    public bool ShowOriginalEnglish { get; set; } = false;
    public double FontSize { get; set; } = 19.0;
    public double Opacity { get; set; } = 1.0;
    public double BarHeight { get; set; } = 86.0;
    public double FloatingLeft { get; set; } = -1;
    public double FloatingTop { get; set; } = -1;
    public double FloatingWidth { get; set; } = 570.0;
    public double FloatingHeight { get; set; } = 86.0;
    public string CustomGlossary { get; set; } = "";
    public int SettingsVersion { get; set; } = 3;

    public static string BaseDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SousTitresFR");

    public static string RuntimeDir => Path.Combine(BaseDir, "runtime");
    public static string ModelsDir => Path.Combine(BaseDir, "models");
    public static string SettingsPath => Path.Combine(BaseDir, "settings.json");

    public static string WhisperModelPath => Path.Combine(ModelsDir, "ggml-large-v3-turbo-q5_0.bin");
    public static string TranslateModelPath => Path.Combine(ModelsDir, "translategemma-4b-it-Q4_K_M.gguf");
    public static string LlamaServerPath => Path.Combine(RuntimeDir, "llama-server.exe");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static AppSettings Load()
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
                if (loaded.SettingsVersion < 3)
                {
                    loaded.FloatingWidth = 570.0;
                    loaded.FloatingHeight = 86.0;
                    loaded.BarHeight = 86.0;
                    loaded.FontSize = 19.0;
                    loaded.IncludeSystemAudio = true;
                    loaded.SettingsVersion = 3;
                    loaded.Save();
                }
                return loaded;
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(BaseDir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // Ignore write errors
        }
    }
}
