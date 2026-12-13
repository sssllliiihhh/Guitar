// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace FretRun.App.Services;

/// <summary>
/// Opens external search links in the user's system browser.
/// FretRun NEVER scrapes, downloads, or accesses internal APIs of Songsterr or any third-party tab site.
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

    public static void OpenSongsterrSearch(string? query)
    {
        string url = BuildSongsterrSearchUrl(query);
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
