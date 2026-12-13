// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace FretRun.App.Services;

/// <summary>
/// Opens official third-party tab websites in the user's system browser so users can
/// legally find and download their own Guitar Pro (.gp/.gp5/.gpx) or MusicXML files.
/// FretRun NEVER scrapes, downloads, or accesses internal APIs of any tab site.
/// </summary>
public static class BrowserHelper
{
    public static string BuildSongsterrSearchUrl(string? query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "https://www.songsterr.com/"
            : $"https://www.songsterr.com/?pattern={Uri.EscapeDataString(trimmed)}";
    }

    public static string BuildUltimateGuitarSearchUrl(string? query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "https://www.ultimate-guitar.com/"
            : $"https://www.ultimate-guitar.com/search.php?search_type=title&value={Uri.EscapeDataString(trimmed)}";
    }

    public static string BuildMuseScoreSearchUrl(string? query)
    {
        string trimmed = (query ?? string.Empty).Trim();
        return string.IsNullOrEmpty(trimmed)
            ? "https://musescore.com/sheetmusic/guitar"
            : $"https://musescore.com/sheetmusic?text={Uri.EscapeDataString(trimmed)}";
    }

    public static string BuildMySongBookUrl() => "https://www.guitar-pro.com/c/10-mysongbook";

    public static void OpenSongsterrSearch(string? query) => OpenUrl(BuildSongsterrSearchUrl(query));
    public static void OpenUltimateGuitarSearch(string? query) => OpenUrl(BuildUltimateGuitarSearchUrl(query));
    public static void OpenMuseScoreSearch(string? query) => OpenUrl(BuildMuseScoreSearchUrl(query));
    public static void OpenMySongBook() => OpenUrl(BuildMySongBookUrl());

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore in headless environments without a shell browser.
        }
    }
}
