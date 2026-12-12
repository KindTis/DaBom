using Dabom.Library;
using System.Globalization;
using System.Windows.Media.Imaging;

namespace Dabom.Main;

public sealed class VideoItemViewModel : LibraryItemViewModel
{
    private readonly LibraryStore _store;
    private VideoRecord _record;
    private VideoFileStatus _fileStatus;
    private BitmapSource? _poster;
    private string? _posterLoadReference;
    private Task? _posterLoad;

    internal VideoItemViewModel(string path, VideoRecord record, LibraryStore store)
    {
        Path = path;
        _store = store;
        _record = record;
    }

    public string Path { get; }
    public VideoFileStatus FileStatus
    {
        get => _fileStatus;
        internal set
        {
            if (!Set(ref _fileStatus, value)) return;
            Raise(nameof(IsFileMissing));
            Raise(nameof(PosterOpacity));
            Raise(nameof(AutomationName));
        }
    }
    public bool IsFileMissing => FileStatus == VideoFileStatus.Missing;
    public double PosterOpacity => IsFileMissing ? 0.5 : 1.0;
    public bool HasImdbRating => _record.ImdbRating is not null;
    public bool HasRottenTomatoesRating => _record.RottenTomatoesRating is not null;
    public bool HasMetacriticRating => _record.MetacriticRating is not null;
    public bool HasRatings => HasImdbRating || HasRottenTomatoesRating || HasMetacriticRating;
    public string ImdbRatingText => _record.ImdbRating?.ToString(
        "0.0",
        CultureInfo.InvariantCulture) ?? string.Empty;
    public string RottenTomatoesRatingText => _record.RottenTomatoesRating is int rating
        ? $"{rating.ToString(CultureInfo.InvariantCulture)}%"
        : string.Empty;
    public string MetacriticRatingText => _record.MetacriticRating is int rating
        ? $"{rating.ToString(CultureInfo.InvariantCulture)}/100"
        : string.Empty;
    public string RatingsAutomationName => string.Join(
        ", ",
        new[]
        {
            HasImdbRating ? $"IMDb 평점 {ImdbRatingText}" : null,
            HasRottenTomatoesRating
                ? $"Rotten Tomatoes 평점 {RottenTomatoesRatingText}"
                : null,
            HasMetacriticRating ? $"Metacritic 평점 {MetacriticRatingText}" : null
        }.OfType<string>());
    private string BaseAutomationName => IsFileMissing
        ? $"{DisplayTitle}, 영상, 파일 없음"
        : $"{DisplayTitle}, 영상";
    public override string AutomationName => HasRatings
        ? $"{BaseAutomationName}, {RatingsAutomationName}"
        : BaseAutomationName;
    public string FileName => System.IO.Path.GetFileName(Path);
    public string[] MediaTags => _record.MediaTags;
    public bool HasMediaTags => MediaTags.Length > 0;
    public string[] VideoTags => MediaTags.Where(IsVideoDetailTag).ToArray();
    public string[] AudioTags => MediaTags.Where(tag => !IsVideoDetailTag(tag)).ToArray();
    public bool HasVideoTags => MediaTags.Any(IsVideoDetailTag);
    public bool HasAudioTags => MediaTags.Any(tag => !IsVideoDetailTag(tag));
    public string VideoTagsAutomationName => string.Join(", ", VideoTags);
    public string AudioTagsAutomationName => string.Join(", ", AudioTags);
    public VideoRecord Record => _record;
    public string DisplayTitle => LibraryRules.DisplayTitle(Path, _record);
    public string OriginalTitle => _record.OriginalTitle ?? string.Empty;
    public string ReleaseYear => _record.ReleaseDate?.Year.ToString() ?? "—";
    public string ReleaseDateText => _record.ReleaseDate is { } date
        ? $"{date.Year}년 {date.Month}월 {date.Day}일"
        : "—";
    public string Director => _record.Director ?? "—";
    public string ActorsText => _record.Actors.Length == 0 ? "—" : string.Join(", ", _record.Actors);
    public string GenresText => _record.Genres.Length == 0 ? "—" : string.Join(", ", _record.Genres);
    public string DurationText => LibraryRules.DurationText(_record.DurationTicks);
    public string FileSizeText => $"{_record.FileSizeBytes / 1024d / 1024d:N1} MB";
    public BitmapSource? Poster => _poster;
    public bool HasPoster => _poster is not null;
    internal bool NeedsPosterLoad =>
        _poster is null && !string.IsNullOrWhiteSpace(_record.Poster);
    internal bool Matches(string query) => LibraryRules.Matches(Path, _record, query);

    internal Task LoadPosterAsync()
    {
        var posterReference = _record.Poster;
        if (string.IsNullOrWhiteSpace(posterReference))
        {
            return Task.CompletedTask;
        }

        if (_posterLoad is not null
            && string.Equals(
                _posterLoadReference,
                posterReference,
                StringComparison.OrdinalIgnoreCase)
            && (!_posterLoad.IsCompleted || _poster is not null))
        {
            return _posterLoad;
        }

        _posterLoadReference = posterReference;
        _posterLoad = LoadPosterCoreAsync(posterReference);
        return _posterLoad;
    }

    internal void Update(VideoRecord record)
    {
        if (!string.Equals(
            _record.Poster,
            record.Poster,
            StringComparison.OrdinalIgnoreCase))
        {
            _poster = null;
            _posterLoadReference = null;
            _posterLoad = null;
        }
        _record = record;
        Raise(string.Empty);
    }

    private static bool IsVideoDetailTag(string tag) => tag is
        "8K" or "4K" or "FHD" or "HD" or
        "Dolby Vision" or "HDR10+" or "HDR10" or "HLG" or "HDR";

    private async Task LoadPosterCoreAsync(string posterReference)
    {
        var path = _store.ResolvePosterPath(posterReference);
        var poster = await Task.Run(() => PosterImage.TryLoad(path));
        if (!string.Equals(
            _record.Poster,
            posterReference,
            StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _poster = poster;
        Raise(nameof(Poster));
        Raise(nameof(HasPoster));
    }
}
