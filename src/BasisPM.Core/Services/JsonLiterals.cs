using System.Globalization;
using System.Text.RegularExpressions;

namespace BasisPM.Core.Services;

/// <summary>
/// System.Text.Json escapes characters outside the Basic Multilingual Plane (emoji such as 📦) as \uXXXX surrogate pairs
/// even with the relaxed encoder. Registry files keep them as literal characters, so serialized text is turned back.
/// </summary>
public static class JsonLiterals
{
    private static readonly Regex SurrogatePair = new(@"(?<=(?:^|[^\\])(?:\\\\)*)\\u(?<high>D[89AB][0-9A-F]{2})\\u(?<low>D[C-F][0-9A-F]{2})",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static string UnescapeSurrogatePairs(string json) =>
        SurrogatePair.Replace(json, m => new string(new[]
        {
            (char)int.Parse(m.Groups["high"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            (char)int.Parse(m.Groups["low"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
        }));
}
