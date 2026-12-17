using System.Globalization;
using System.Text.Json;
using MVoxel.Core;

namespace MVoxel;

/// <summary>Only localize built-in text. User content and serialized identifiers stay unchanged.</summary>
public static class UiText
{
    private static string PreferencePath => Path.Combine(AppPaths.ConfigDirectory, "language.txt");
    public static bool English { get; } = ReadPreference();
    internal static bool NextEnglish { get; private set; } = English;
    internal static string? SaveError { get; private set; }

    private static readonly Lazy<Dictionary<string, string>> Catalog = new(() =>
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream("MVoxel.English.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    });

    private static bool ReadPreference()
    {
        try
        {
            if (File.Exists(PreferencePath))
            {
                var value = File.ReadAllText(PreferencePath).Trim();
                if (value is "en" or "zh") return value == "en";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh";
    }

    internal static void Select(bool english)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ConfigDirectory);
            AtomicFile.WriteText(PreferencePath, english ? "en" : "zh");
            NextEnglish = english;
            SaveError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SaveError = e.Message;
        }
    }

    internal static string Translate(string source) => Catalog.Value.GetValueOrDefault(source, source);

    public static string Get(string source) => English ? Translate(source) : source;

    public static string Format(FormattableString source) =>
        string.Format(CultureInfo.CurrentCulture, Get(source.Format), source.GetArguments());
}
