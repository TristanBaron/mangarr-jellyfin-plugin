namespace Jellyfin.Plugin.Mangarr.Mangarr;

// Extraits des réponses de l'API v1 de Mangarr. Les listes peuvent être absentes ou nulles.
public sealed record MangarrGroup(long Id, string Name, string? Builtin, List<string>? Permissions, bool AutoApproveRequests)
{
    public bool IsAdmins => Builtin == "admins";

    public bool CanRequest => Permissions?.Contains("requests.create") == true;
}

public sealed record MangarrUser(long Id, string Username, string? DisplayName, long GroupId, bool Disabled);

public sealed record MetadataModule(long Id, string Name, string? Provider);

public sealed record MetadataRef(string? Provider, string? Id);

public sealed record OpenRequest(long Id, string Status, bool Mine);

public sealed record LookupCandidate
{
    public long ModuleId { get; init; }

    public string? ModuleName { get; init; }

    public string? Provider { get; init; }

    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public List<string>? AltTitles { get; init; }

    public string? Description { get; init; }

    public string? Status { get; init; }

    public int Year { get; init; }

    public List<string>? Genres { get; init; }

    public string? CoverUrl { get; init; }

    public string? Format { get; init; }

    public string? Url { get; init; }

    public Dictionary<string, string>? ExternalIds { get; init; }

    public List<MetadataRef>? Also { get; init; }

    public long ExistingSeriesId { get; init; }

    public OpenRequest? Request { get; init; }
}

public sealed record LookupResponse
{
    public List<LookupCandidate>? Results { get; init; }

    public List<string>? Errors { get; init; }

    public List<MetadataModule>? Modules { get; init; }

    public List<string>? Skipped { get; init; }

    public long ModuleId { get; init; }
}

public sealed record DiscoverSourceItem(string Title, string? SourceName, string? ThumbnailUrl, long ExistingSeriesId);

public sealed record DiscoverLibraryItem(
    long SeriesId,
    string Title,
    string? Description,
    string? Status,
    List<string>? Genres,
    List<string>? MatchingGenres,
    string? LatestChapter,
    DateTimeOffset ChangedAt);

public sealed record DiscoverResponse(List<DiscoverSourceItem>? Popular, List<DiscoverLibraryItem>? Recommendations, List<DiscoverLibraryItem>? Updates);

public sealed record RequestMetadata(
    string? CoverUrl,
    int Year,
    string? Description,
    string? Format,
    string? Url,
    long ModuleId = 0,
    string? Provider = null,
    string? Id = null,
    List<string>? AltTitles = null);

public sealed record MangarrPermissions(List<string>? Permissions);

public sealed record AuthStatus(MangarrPermissions? Account);

public sealed record OfferedLanguages(List<string>? Defaults, List<string>? Languages);

public sealed record SourceManga(string Url, string? EngineRef, string Title, string? ThumbnailUrl, int? ChapterCount);

public sealed record ChapterSummary(int Count);

public sealed record QuickCandidate(long ModuleId, string SourceId, string SourceName, string? Lang, SourceManga Manga, double Score, ChapterSummary? Chapters);

public sealed record SourceResults(long ModuleId, string SourceId, string SourceName, string? Lang, List<SourceManga>? Results);

public sealed record SearchedSource(string SourceName, string? Error);

public sealed record QuickSearchResponse(QuickCandidate? Match, List<QuickCandidate>? Top, List<SourceResults>? Groups, List<SearchedSource>? Searched, List<string>? Remaining);

public sealed record MangarrRequest
{
    public long Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public RequestMetadata? Metadata { get; init; }

    public string? Kind { get; init; }

    public string? Language { get; init; }

    public long WorkId { get; init; }

    public long SeriesId { get; init; }

    public string Status { get; init; } = string.Empty;

    public string? Reason { get; init; }

    public DateTime CreatedAt { get; init; }

    public int Count { get; init; }

    public bool Mine { get; init; }
}

public sealed record QueueLive(int Done, int Total);

public sealed record QueueJob(long SeriesId, long ChapterId, string Status, string? Chapter, bool IsUpgrade, int PagesDone, int PagesTotal, QueueLive? Live);

public sealed record QuietEffects(bool PauseDownloads);

public sealed record QueueState(bool Paused, QuietEffects? Quiet);

public sealed record QueueResponse(List<QueueJob>? Items, int Total, QueueState? State);

public sealed record SeriesStats(int FileCount, int MissingCount);

public sealed record SeriesDetails(SeriesStats? Stats);

public sealed record SeriesEdition(long Id);

/// <param name="Path">Dossier de la série sous son dossier racine.</param>
public sealed record SeriesFolder(long Id, string Path, List<SeriesEdition>? Editions = null, long RootFolderId = 0);

public sealed record RootFolder(long Id, string Path);

/// <param name="RelativePath">Chemin du fichier dans le dossier de la série.</param>
public sealed record ChapterFile(string RelativePath, int PageCount = 0);

public sealed record ChapterReader(long UserId, bool Completed, int Page, DateTimeOffset? ReadAt);

public sealed record ChapterDetails(long Id, ChapterFile? File, List<ChapterReader>? ReadBy);

public sealed record ReadPage(int Number);

public sealed record ReadPosition(int Page, bool Completed);

public sealed record ChapterReading(List<ReadPage>? Pages, ReadPosition? Progress);

public sealed record ReadingChanged(long UserId, List<long>? ChapterIds);

public sealed record MangarrEvent(string? Type, long SeriesId, ReadingChanged? Payload);

public sealed record CreatedRequest(MangarrRequest Request, bool Joined);
