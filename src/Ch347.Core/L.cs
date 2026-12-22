using System.Globalization;
using System.Text.Json;

namespace Ch347.Core;

/// <summary>Texts in the three languages of the original program and Brazilian Portuguese.</summary>
public static class L
{
    public static readonly (string Code, string Name)[] Languages = [("en", "English"), ("pt-BR", "Português (Brasil)"), ("zh-CN", "简体中文"), ("zh-TW", "繁體中文")];
    private static readonly Dictionary<string, Dictionary<string, string>> All = Languages.ToDictionary(l => l.Code, l => LoadLang(l.Code));
    public static string Current { get; private set; } = "en";
    public static event Action? Changed;

    public static void Set(string? code)
    {
        if (code == null || !All.ContainsKey(code)) code = "en";
        Current = code;
        Changed?.Invoke();
    }

    public static IReadOnlyDictionary<string, string> Table(string code) => All[code];
    public static string T(string key, params object[] args) => Fmt(All[Current].GetValueOrDefault(key) ?? All["en"].GetValueOrDefault(key) ?? key, args);
    public static string En(string key, params object[] args) => Fmt(All["en"].GetValueOrDefault(key) ?? key, args);

    private static string Fmt(string s, object[] a) => a.Length == 0 ? s : string.Format(CultureInfo.InvariantCulture, s, a);

    private static Dictionary<string, string> LoadLang(string code)
    {
        using var s = typeof(L).Assembly.GetManifestResourceStream($"lang.{code}.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s)!;
    }
}
