// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.RegularExpressions;
using AlphaTab.Model;

namespace FretRun.Import;

internal static partial class LegacyTabText
{
    private static readonly Encoding Cyrillic = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
    private const string RussianVowels = "аеёиоуыэюяАЕЁИОУЫЭЮЯ";

    // Older Guitar Pro files can contain Windows-1251 bytes saved as Latin characters,
    // even in a Unicode GPX document. Match whole suspect words to preserve Latin accents.
    [GeneratedRegex(@"(?<![\p{L}\p{M}])[\u00A8\u00B8\u00C0-\u00FF]{3,}(?![\p{L}\p{M}])")]
    private static partial Regex LegacyWord();

    public static void RestoreCyrillic(Score score)
    {
        bool cyrillicContext = ContainsCyrillic(score.Title) || ContainsCyrillic(score.Artist)
            || score.Tracks.Any(track => ContainsCyrillic(track.Name));
        score.Title = Restore(score.Title, cyrillicContext);
        score.Artist = Restore(score.Artist, cyrillicContext);

        foreach (var track in score.Tracks)
        {
            track.Name = Restore(track.Name, cyrillicContext);
            track.ShortName = Restore(track.ShortName, cyrillicContext);
        }

        foreach (var bar in score.MasterBars)
        {
            if (bar.Section is { } section)
            {
                section.Text = Restore(section.Text, cyrillicContext);
                section.Marker = Restore(section.Marker, cyrillicContext);
            }
        }
    }

    private static bool ContainsCyrillic(string text) => text.Any(c => c is >= '\u0410' and <= '\u044F' or 'Ё' or 'ё');

    private static string Restore(string text, bool cyrillicContext)
    {
        var matches = LegacyWord().Matches(text);
        if (matches.Count == 0) return text;
        bool hasEvidence = cyrillicContext || matches.Any(match => match.Length >= 4 && LooksCyrillic(match.Value));
        if (!hasEvidence) return text;

        return LegacyWord().Replace(text, match => LooksCyrillic(match.Value) ? Decode(match.Value) : match.Value);
    }

    private static bool LooksCyrillic(string word)
    {
        if (!word.Any(c => c is >= '\u00E0' and <= '\u00FF' or '\u00B8')) return false;
        string decoded = Decode(word);
        int vowels = decoded.Count(RussianVowels.Contains);
        return vowels > 0 && vowels < decoded.Length;
    }

    private static string Decode(string word) => Cyrillic.GetString(Encoding.Latin1.GetBytes(word));
}
