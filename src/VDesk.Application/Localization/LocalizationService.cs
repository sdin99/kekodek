using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace VDesk.Application.Localization;

public sealed record LocaleOption(string Code, string DisplayName);

public sealed class LocalizationService : INotifyPropertyChanged
{
    private static readonly IReadOnlyDictionary<string, string> ResourceMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["ko"] = "ko-KR.json",
        ["en"] = "en-US.json",
        ["ja"] = "ja-JP.json",
        ["zh"] = "zh-CN.json"
    };

    public static IReadOnlyList<LocaleOption> SupportedLocales { get; } =
    [
        new("ko", "한국어 (ko-KR)"),
        new("en", "English (en-US)"),
        new("ja", "日本語 (ja-JP)"),
        new("zh", "简体中文 (zh-CN)")
    ];

    private static readonly Lazy<LocalizationService> FallbackInstance = new(() => new LocalizationService("auto"));
    private static readonly AsyncLocal<LocalizationService?> ScopedCurrent = new();
    private static volatile LocalizationService? _processDefault;

    public static LocalizationService Current => ScopedCurrent.Value ?? _processDefault ?? FallbackInstance.Value;
    public static string T(string key) => Current.Get(key);
    public static string Tf(string key, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, Current.Get(key), args);

    public LocalizationService MakeProcessDefault()
    {
        _processDefault = this;
        ScopedCurrent.Value = this;
        return this;
    }

    private readonly Dictionary<string, Dictionary<string, string>> _catalog = new(StringComparer.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;

    public string CurrentCode { get; private set; } = "en";
    public bool IsAutoMode { get; private set; }

    public LocalizationService(string initialLanguage = "auto")
    {
        LoadEmbeddedLocales();
        SetLanguage(initialLanguage);
        ScopedCurrent.Value = this;
    }

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (_catalog.TryGetValue(CurrentCode, out var current) && current.TryGetValue(key, out var val))
        {
            return val;
        }

        if (_catalog.TryGetValue("en", out var fallback) && fallback.TryGetValue(key, out var enVal))
        {
            return enVal;
        }

        return key;
    }

    public void SetLanguage(string codeOrAuto)
    {
        var isAuto = string.Equals(codeOrAuto, "auto", StringComparison.OrdinalIgnoreCase);
        IsAutoMode = isAuto;
        var target = isAuto
            ? DetectSystemCode()
            : NormalizeCode(codeOrAuto);

        if (!_catalog.ContainsKey(target))
        {
            target = "en";
        }

        ScopedCurrent.Value = this;
        if (string.Equals(CurrentCode, target, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CurrentCode = target;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentCode)));
    }

    private void LoadEmbeddedLocales()
    {
        var asm = typeof(LocalizationService).Assembly;
        var names = asm.GetManifestResourceNames();

        foreach (var (code, fileSuffix) in ResourceMap)
        {
            var resName = names.FirstOrDefault(n => n.EndsWith(fileSuffix, StringComparison.OrdinalIgnoreCase));
            if (resName is null) continue;

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) continue;

            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
            if (dict is not null)
            {
                _catalog[code] = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private static string DetectSystemCode() =>
        NormalizeCode(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);

    private static string NormalizeCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "en";
        var two = code.Split('-', '_')[0].ToLowerInvariant();
        return ResourceMap.ContainsKey(two) ? two : "en";
    }
}
