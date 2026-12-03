using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Data;

namespace M57.App.Localization;

public enum UiLanguage
{
    EnUs,
    ZhCn,
}

/// <summary>
/// 全局 UI 多语言服务（支持运行期热切换 EN / 中文，并持久化至 ui_prefs.json）。
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    private static readonly object Sync = new();
    private UiLanguage _currentLanguage = UiLanguage.EnUs;

    public event PropertyChangedEventHandler? PropertyChanged;
    public static event Action<UiLanguage>? LanguageChanged;

    public UiLanguage CurrentLanguage => _currentLanguage;
    public bool IsChinese => _currentLanguage == UiLanguage.ZhCn;
    public bool IsEnglish => _currentLanguage == UiLanguage.EnUs;
    public string CurrentCode => _currentLanguage == UiLanguage.ZhCn ? "zh-CN" : "en-US";

    /// <summary>供 WPF XAML 绑定的索引器（配合 {loc:Tr Key} 实现全窗口热更新）。</summary>
    public string this[string key] => Get(key);

    public static string T(string key) => Instance.Get(key);

    public static string F(string key, params object?[] args)
    {
        var fmt = Instance.Get(key);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, fmt, args);
        }
        catch
        {
            return fmt;
        }
    }

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        if (_currentLanguage == UiLanguage.ZhCn && StringsZh.Map.TryGetValue(key, out var zh))
            return zh;
        if (StringsEn.Map.TryGetValue(key, out var en))
            return en;
        return key;
    }

    public void SetLanguage(UiLanguage language, bool persist = true)
    {
        if (_currentLanguage == language)
        {
            if (persist) SavePreference(language);
            return;
        }
        _currentLanguage = language;
        if (persist) SavePreference(language);
        NotifyAllChanged();
        LanguageChanged?.Invoke(language);
    }

    public void SetLanguageCode(string? code, bool persist = true)
    {
        var lang = string.Equals(code?.Trim(), "zh-CN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(code?.Trim(), "zh", StringComparison.OrdinalIgnoreCase)
            ? UiLanguage.ZhCn
            : UiLanguage.EnUs;
        SetLanguage(lang, persist);
    }

    public void ToggleLanguage() => SetLanguage(_currentLanguage == UiLanguage.ZhCn ? UiLanguage.EnUs : UiLanguage.ZhCn, persist: true);

    public void LoadSavedLanguage()
    {
        try
        {
            var path = GetPrefsPath();
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("language", out var prop))
                SetLanguageCode(prop.GetString(), persist: false);
        }
        catch
        {
            // 偏好读取失败时保持默认英文
        }
    }

    private void NotifyAllChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(Binding.IndexerName));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChinese)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnglish)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static string GetPrefsPath()
    {
        var dataDir = Environment.GetEnvironmentVariable("M57_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "M57TestPlatform");
        return Path.Combine(dataDir, "ui_prefs.json");
    }

    private static void SavePreference(UiLanguage language)
    {
        try
        {
            var path = GetPrefsPath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = JsonSerializer.Serialize(new { language = language == UiLanguage.ZhCn ? "zh-CN" : "en-US" },
                new JsonSerializerOptions { WriteIndented = true });
            var tmp = path + ".tmp";
            lock (Sync)
            {
                File.WriteAllText(tmp, payload);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch
        {
            // 持久化失败不影响运行期切换
        }
    }
}
