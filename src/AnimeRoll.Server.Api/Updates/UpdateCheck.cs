using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace AnimeRoll.Server.Api.Updates;

/// Current: version of the running server. Channel: "nightly" or "stable", taken from that version.
/// Latest and Url are null when the channel has no release yet; Error is set when GitHub could not be read,
/// and then UpdateAvailable = false does not mean "up to date".
public sealed record UpdateStatus(string? Current, string Channel, bool UpdateAvailable, string? Latest, string? Url, string? Error);

/// Compares the running server with the GitHub releases, through the version.json asset each one carries.
/// Only a notice: nothing is downloaded or installed.
public sealed class UpdateChecker(HttpClient http, IMemoryCache cache)
{
    private const string Releases = "https://github.com/KuroZetsubou/AnimeRoll-Server/releases";
    private sealed record Release(string Version, string Url);

    public async Task<UpdateStatus> CheckAsync(string? current, CancellationToken ct)
    {
        var running = SemVersion.Parse(current);
        var nightly = running?.PreRelease.FirstOrDefault() == "nightly";
        var channel = nightly ? "nightly" : "stable";
        if (running is null) return new(current, channel, false, null, null, "Versione del server sconosciuta.");

        var key = $"update:{current}";
        if (cache.TryGetValue(key, out UpdateStatus? cached)) return cached!;

        UpdateStatus status;
        try
        {
            // A stable server is offered only stable releases; a nightly one also the stable that follows it.
            var found = new List<Release>();
            if (await ReadAsync("latest/download", null, ct) is { } stable) found.Add(stable);
            if (nightly && await ReadAsync("download/nightly", "nightly", ct) is { } night) found.Add(night);
            var latest = found.MaxBy(r => SemVersion.Parse(r.Version)!);
            var newer = latest != null && SemVersion.Parse(latest.Version)!.CompareTo(running) > 0;
            status = new(current, channel, newer, latest?.Version, latest?.Url, null);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            status = new(current, channel, false, null, null, "Controllo aggiornamenti non riuscito: " + e.Message);
        }
        return cache.Set(key, status, status.Error == null ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5));
    }

    /// Null when there is no such release (or it has no version.json).
    private async Task<Release?> ReadAsync(string path, string? tag, CancellationToken ct)
    {
        using var res = await http.GetAsync($"{Releases}/{path}/version.json", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var version = json.RootElement.ValueKind == JsonValueKind.Object
            && json.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (SemVersion.Parse(version) is null) throw new JsonException("version.json senza una versione valida.");
        return new(version!, $"{Releases}/tag/{tag ?? "v" + version}");
    }
}

/// The part of Semantic Versioning needed here: X.Y.Z[-pre.release][+build], ordered as in semver.org §11.
public sealed record SemVersion(int Major, int Minor, int Patch, string[] PreRelease) : IComparable<SemVersion>
{
    public static SemVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('+')[0].Split('-', 2);
        var core = parts[0].Split('.');
        if (core.Length != 3) return null;
        var n = new int[3];
        for (var i = 0; i < 3; i++)
            if (!int.TryParse(core[i], System.Globalization.NumberStyles.None, null, out n[i])) return null;
        return new(n[0], n[1], n[2], parts.Length > 1 ? parts[1].Split('.') : []);
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null) return 1;
        var c = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (c != 0) return c;
        // 1.0.0 comes after 1.0.0-anything.
        if (PreRelease.Length == 0 || other.PreRelease.Length == 0) return other.PreRelease.Length.CompareTo(PreRelease.Length);
        for (var i = 0; i < Math.Min(PreRelease.Length, other.PreRelease.Length); i++)
        {
            var (a, b) = (PreRelease[i], other.PreRelease[i]);
            var aNum = long.TryParse(a, System.Globalization.NumberStyles.None, null, out var x);
            var bNum = long.TryParse(b, System.Globalization.NumberStyles.None, null, out var y);
            c = aNum && bNum ? x.CompareTo(y) : aNum ? -1 : bNum ? 1 : string.CompareOrdinal(a, b);
            if (c != 0) return c;
        }
        return PreRelease.Length.CompareTo(other.PreRelease.Length);
    }
}

public static class UpdateEndpoints
{
    public static void MapUpdates(this IEndpointRouteBuilder app, string? version) =>
        app.MapGet("/api/updates", (UpdateChecker checker, CancellationToken ct) => checker.CheckAsync(version, ct))
            .WithTags("Updates").RequireAuthorization();
}
