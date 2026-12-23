namespace BrewForge.Application.Common;

/// <summary>
/// The language of the current request, from its <c>Accept-Language</c> header (set by the API's middleware).
/// Vietnamese unless the client asks for English. Kept apart from CultureInfo so number and date
/// formatting stay as they are.
/// </summary>
public static class Lang
{
    private static readonly AsyncLocal<bool> English = new();

    public static bool IsEnglish
    {
        get => English.Value;
        set => English.Value = value;
    }

    /// <summary>The Vietnamese or the English text, whichever the request asked for.</summary>
    public static string T(string vi, string en) => English.Value ? en : vi;
}
