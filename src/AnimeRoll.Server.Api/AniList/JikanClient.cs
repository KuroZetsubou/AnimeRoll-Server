using System.Text.Json.Nodes;

namespace AnimeRoll.Server.Api.AniList;

/// Episode names from MyAnimeList through Jikan (https://jikan.moe): the official MAL API has no episode list.
/// No account is needed; only the public MAL id of the title is sent.
public sealed class JikanClient(HttpClient http)
{
    public async Task<List<(double Number, string Title)>> EpisodesAsync(int malId, CancellationToken ct)
    {
        var result = new List<(double, string)>();
        // 100 episodes per page; 20 pages cover even the longest series.
        for (var page = 1; page <= 20; page++)
        {
            var json = await http.GetFromJsonAsync<JsonObject>($"https://api.jikan.moe/v4/anime/{malId}/episodes?page={page}", ct);
            foreach (var e in json?["data"]?.AsArray() ?? [])
                if (e?["mal_id"] is { } n && e["title"]?.ToString() is { Length: > 0 } title)
                    result.Add((n.GetValue<int>(), title));
            if (json?["pagination"]?["has_next_page"]?.GetValue<bool>() != true) break;
            await Task.Delay(400, ct);   // Jikan allows 3 requests per second
        }
        return result;
    }
}
