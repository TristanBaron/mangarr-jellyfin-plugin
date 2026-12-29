using System.Globalization;
using Jellyfin.Plugin.Mangarr.Accounts;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Mangarr.Mangarr;

/// <param name="State">« downloading », « waiting », « paused » ou « failed » quand il ne reste que des échecs.</param>
/// <param name="Done">Chapitres déjà dans la bibliothèque.</param>
/// <param name="Percent">Avancement de toute la série, chapitre en cours compris.</param>
/// <param name="Chapter">Chapitre en cours, s'il y en a un.</param>
public sealed record DownloadProgress(string State, int Done, int Total, int Percent, int Failed, string? Chapter, int Page, int Pages);

/// <summary>Progression des téléchargements, lue dans la file de Mangarr avec le compte de la personne.</summary>
public sealed class ProgressService
{
    private const int PageSize = 500;
    private const int MaxPages = 10;

    private readonly AccountService _accounts;
    private readonly ILogger<ProgressService> _logger;

    public ProgressService(AccountService accounts, ILogger<ProgressService> logger)
    {
        _accounts = accounts;
        _logger = logger;
    }

    public static bool IsAllowed(IReadOnlyCollection<string> permissions) => permissions.Contains("activity.view");

    /// <summary>La demande a une série dans Mangarr, dont des chapitres peuvent être en téléchargement.</summary>
    public static bool IsTracked(MangarrRequest request) => request is { SeriesId: > 0, Status: "approved" or "available" };

    /// <summary>Progression des séries qui ont encore des chapitres dans la file. Une panne ne doit pas masquer les demandes.</summary>
    public async Task<IReadOnlyDictionary<long, DownloadProgress>> ForSeriesAsync(JellyfinUser user, IReadOnlySet<long> series, CancellationToken ct)
    {
        try
        {
            var (jobs, paused) = await QueueAsync(user, ct).ConfigureAwait(false);
            var results = await Task.WhenAll(jobs.Where(j => !j.IsUpgrade && series.Contains(j.SeriesId)).GroupBy(j => j.SeriesId).Select(async group =>
            {
                var details = await _accounts.CallAsync<SeriesDetails>(
                    user,
                    HttpMethod.Get,
                    "api/v1/series/" + group.Key.ToString(CultureInfo.InvariantCulture),
                    null,
                    ct).ConfigureAwait(false);
                return (group.Key, Progress: Summarize([.. group], details.Stats ?? new SeriesStats(0, 0), paused));
            })).ConfigureAwait(false);
            return results.ToDictionary(r => r.Key, r => r.Progress);
        }
        catch (MangarrException e)
        {
            _logger.LogWarning(e, "La progression des téléchargements est indisponible");
            return new Dictionary<long, DownloadProgress>();
        }
    }

    private static DownloadProgress Summarize(List<QueueJob> jobs, SeriesStats stats, bool paused)
    {
        var active = jobs.FindAll(j => j.Status != "failed");
        var running = active.FindAll(j => j.Status is "downloading" or "processing" or "importing");
        var waiting = active.Select(j => j.ChapterId).ToHashSet();
        // Un échec reste dans la file même quand le chapitre a été relancé.
        var failed = jobs.Where(j => j.Status == "failed").Select(j => j.ChapterId).Where(c => !waiting.Contains(c)).Distinct().Count();

        // Un chapitre demandé à l'unité est dans la file sans compter parmi les manquants.
        var total = stats.FileCount + Math.Max(stats.MissingCount, waiting.Count + failed);
        var current = running.Find(j => j.Status == "downloading") ?? running.FirstOrDefault();
        var (page, pages) = current?.Status == "downloading" ? Pages(current) : (0, 0);
        var state = running.Count > 0 ? "downloading"
            : active.Count == 0 ? "failed"
            : paused || active.TrueForAll(j => j.Status == "paused") ? "paused"
            : "waiting";
        return new DownloadProgress(
            state,
            stats.FileCount,
            total,
            (int)((stats.FileCount + running.Sum(Fraction)) * 100 / total),
            failed,
            current?.Chapter,
            page,
            pages);
    }

    private static (int Page, int Pages) Pages(QueueJob job)
    {
        var (done, total) = job.Live is { Total: > 0 } live ? (live.Done, live.Total) : (job.PagesDone, job.PagesTotal);
        return (Math.Clamp(done, 0, Math.Max(total, 0)), Math.Max(total, 0));
    }

    /// <summary>Un chapitre n'est entier qu'une fois rangé dans la bibliothèque : il compte alors parmi les fichiers.</summary>
    private static double Fraction(QueueJob job)
    {
        if (job.Status != "downloading")
        {
            return 0.95;
        }

        var (page, pages) = Pages(job);
        return pages == 0 ? 0 : 0.95 * page / pages;
    }

    private async Task<(List<QueueJob> Jobs, bool Paused)> QueueAsync(JellyfinUser user, CancellationToken ct)
    {
        var jobs = new List<QueueJob>();
        var paused = false;
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await _accounts.CallAsync<QueueResponse>(
                user,
                HttpMethod.Get,
                string.Create(CultureInfo.InvariantCulture, $"api/v1/queue?kind=download&status=downloading,processing,importing,queued,paused,failed&page={page}&pageSize={PageSize}"),
                null,
                ct).ConfigureAwait(false);
            jobs.AddRange(response.Items ?? []);
            paused = response.State is { Paused: true } or { Quiet.PauseDownloads: true };
            if (page * PageSize >= response.Total)
            {
                break;
            }
        }

        return (jobs, paused);
    }
}
