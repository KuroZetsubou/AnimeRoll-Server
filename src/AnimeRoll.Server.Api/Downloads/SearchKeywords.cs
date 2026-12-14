using AnimeRoll.Server.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace AnimeRoll.Server.Api.Downloads;

/// Remembers, per series and source, the words that found what was downloaded.
/// Stored under the AniList id and under the title, so it is found with or without a match.
public static class SearchKeywords
{
    private static List<string> Keys(string? title, int? aniListId)
    {
        var keys = new List<string>(2);
        if (aniListId is > 0) keys.Add($"al:{aniListId}");
        if (!string.IsNullOrWhiteSpace(title)) keys.Add($"t:{title.Trim().ToLowerInvariant()}");
        return keys;
    }

    /// Adds or updates the rows; the caller saves.
    public static async Task RememberAsync(AppDb db, string source, string title, int? aniListId, string? query)
    {
        query = query?.Trim();
        if (string.IsNullOrEmpty(query)) return;
        foreach (var key in Keys(title, aniListId))
        {
            var row = await db.SearchKeywords.FirstOrDefaultAsync(k => k.SeriesKey == key && k.Source == source);
            if (row is null) db.SearchKeywords.Add(new SearchKeyword { SeriesKey = key, Source = source, Query = query });
            else { row.Query = query; row.UpdatedAt = DateTime.UtcNow; }
        }
    }

    /// Source id → saved words. The AniList match wins over the title.
    public static async Task<Dictionary<string, string>> ForSeriesAsync(AppDb db, string? title, int? aniListId)
    {
        var keys = Keys(title, aniListId);
        var rows = await db.SearchKeywords.Where(k => keys.Contains(k.SeriesKey)).ToListAsync();
        return rows.GroupBy(r => r.Source).ToDictionary(g => g.Key, g => g.OrderBy(r => keys.IndexOf(r.SeriesKey)).First().Query);
    }
}
