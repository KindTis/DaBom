using Dabom.Library;
using Dabom.Metadata;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Dabom.Diagnostics;

internal enum LogAction
{
    AppStart, AppExit, UnhandledException, Scan, MetadataSearch, MetadataDetails,
    MetadataHttp, RatingsLookup, RatingsHttp, LibraryLoad, LibrarySave, MetadataSave,
    Playback, DeleteFile, Locations, Logging
}

internal enum LogOutcome { Started, Success, NotFound, NoRatings, Failed, Cancelled, Dropped }
internal enum LogProvider { Tmdb, Omdb }

internal sealed class ActivityLog : IDisposable
{
    private const long SegmentBytes = 5_000_000;
    private static readonly Regex OwnFile = new(@"\Adabom-activity-([0-9]{8})-([0-9]{6})\.jsonl\z", RegexOptions.CultureInvariant);
    private static readonly Regex Sensitive = new(@"(?i)://|https?:|[?&#=\r\n]|authorization|bearer|api[-_ ]?key|access[-_ ]?key|token|password|secret|credential|\bsk-[a-z0-9_-]{6,}|\bAKIA[A-Z0-9]{16}|\bbasic\s+[a-z0-9+/]{16,}", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly string AppVersion = typeof(ActivityLog).Assembly.GetName().Version?.ToString() ?? "unknown";
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(1024)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly AsyncLocal<Operation?> _current = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly long _maxBytes;
    private readonly string? _directory;
    private readonly Task _writer;
    private long _dropped;
    private int _disposed;

    public ActivityLog(string directory, Func<DateTimeOffset>? utcNow = null, long maxBytes = 50_000_000)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _maxBytes = Math.Max(0, maxBytes);
        try { _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)); }
        catch { /* Logging must not prevent the application from starting. */ }
        // A dedicated worker keeps synchronous file and named-mutex ownership on one thread.
        _writer = Task.Factory.StartNew(WriteLoop, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public Operation Begin(LogAction action, string? filePath = null, LogProvider? provider = null,
        string? providerId = null, string? imdbId = null)
    {
        var parent = _current.Value;
        while (parent is not null && parent.IsDisposed) parent = parent.Parent;
        var operation = new Operation(this, parent, action, filePath, provider, providerId, imdbId);
        _current.Value = operation;
        Record(operation, LogOutcome.Started);
        return operation;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        try { _writer.Wait(TimeSpan.FromSeconds(2)); }
        catch { /* Shutdown is bounded even when logging fails. */ }
    }

    private DateTimeOffset UtcNow()
    {
        try { return _utcNow().ToUniversalTime(); }
        catch { return DateTimeOffset.UtcNow; }
    }

    private void Record(Operation operation, LogOutcome outcome)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var entry = new Entry
            {
                TimestampUtc = UtcNow(), OperationId = operation.Id,
                ParentOperationId = operation.Parent?.Id, Action = operation.Action,
                Outcome = outcome, DurationMs = Stopwatch.GetElapsedTime(operation.Started).TotalMilliseconds,
                FileName = operation.FileName, Provider = operation.Provider,
                ProviderId = SafeId(operation.ProviderId, false), ImdbId = SafeId(operation.ImdbId, true),
                HttpStatus = operation.HttpStatus, Count = operation.Count,
                Added = operation.Added, Missing = operation.Missing, Failed = operation.Failed,
                ImdbRating = operation.ImdbRating is { } rating && double.IsFinite(rating) ? rating : null,
                RottenTomatoesRating = operation.RottenTomatoesRating,
                MetacriticRating = operation.MetacriticRating,
                RatingsFailure = Defined(operation.RatingsFailure), MetadataFailure = Defined(operation.MetadataFailure),
                ChangedFields = operation.ChangedFields?.Where(Enum.IsDefined).Distinct().ToArray(),
                RatingsChanged = operation.RatingsChanged,
                ErrorType = operation.ErrorType
            };
            if (!_queue.Writer.TryWrite(entry)) Interlocked.Increment(ref _dropped);
        }
        catch { /* Malformed diagnostic data must not affect the operation. */ }
    }

    private void WriteLoop()
    {
        try
        {
            if (_directory is null || _maxBytes == 0) return;
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_directory.ToUpperInvariant())));
            using var mutex = new Mutex(false, "Dabom.ActivityLog." + key);
            Directory.CreateDirectory(_directory);
            while (_queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                while (_queue.Reader.TryRead(out var entry))
                {
                    if (!TryWrite(mutex, entry)) Interlocked.Increment(ref _dropped);
                    WriteDropped(mutex);
                }
            }
            WriteDropped(mutex);
        }
        catch { /* Missing permissions, disk failures and shutdown races are non-fatal. */ }
    }

    private void WriteDropped(Mutex mutex)
    {
        var count = Interlocked.Exchange(ref _dropped, 0);
        if (count == 0) return;
        if (!TryWrite(mutex, new Entry
        {
            TimestampUtc = UtcNow(), OperationId = Guid.NewGuid().ToString("N"),
            Action = LogAction.Logging, Outcome = LogOutcome.Dropped, Count = count
        })) Interlocked.Add(ref _dropped, count);
    }

    private bool TryWrite(Mutex mutex, Entry entry)
    {
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(250)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return false;
            var today = DateOnly.FromDateTime(UtcNow().UtcDateTime);
            var files = OwnFiles();
            foreach (var file in files.Where(f => f.Day < today.AddDays(-6)).ToArray())
            {
                File.Delete(file.Info.FullName);
                files.Remove(file);
            }
            // Serialize only this fixed schema; never serialize exceptions or caller objects.
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, JsonOptions) + "\n");
            var limit = Math.Min(SegmentBytes, _maxBytes);
            if (bytes.LongLength > limit)
            {
                TrimToBudget(files, 0);
                return false;
            }
            var day = DateOnly.FromDateTime(entry.TimestampUtc.UtcDateTime);
            if (day < today.AddDays(-6)) return true;
            var current = files.Where(f => f.Day == day).MaxBy(f => f.Sequence);
            var sequence = current?.Sequence ?? 0;
            if (current is not null && current.Info.Length + bytes.Length > limit)
            {
                sequence++;
                current = null;
            }
            if (sequence > 999999) return false;
            var name = string.Create(CultureInfo.InvariantCulture, $"dabom-activity-{day:yyyyMMdd}-{sequence:D6}.jsonl");
            var path = Path.Combine(_directory!, name);
            // An unrelated reparse-point with our name is neither an append nor deletion target.
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            TrimToBudget(files, bytes.Length);
            // Every cooperating instance takes this mutex for both retention and append.
            using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            output.Write(bytes);
            return true;
        }
        catch { return false; }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); }
                catch { /* Logging must not propagate an OS synchronization failure. */ }
            }
        }
    }

    private void TrimToBudget(List<OwnedFile> files, long additionalBytes)
    {
        var total = files.Sum(f => f.Info.Length);
        foreach (var file in files.OrderBy(f => f.Day).ThenBy(f => f.Sequence))
        {
            if (total + additionalBytes <= _maxBytes) break;
            File.Delete(file.Info.FullName);
            total -= file.Info.Length;
        }
    }

    private List<OwnedFile> OwnFiles()
    {
        var result = new List<OwnedFile>();
        foreach (var path in Directory.EnumerateFiles(_directory!, "dabom-activity-*.jsonl"))
        {
            var info = new FileInfo(path);
            var match = OwnFile.Match(info.Name);
            if (match.Success && (info.Attributes & FileAttributes.ReparsePoint) == 0 &&
                DateOnly.TryParseExact(match.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day))
                result.Add(new(info, day, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)));
        }
        return result;
    }

    private static T? Defined<T>(T? value) where T : struct, Enum =>
        value is { } item && Enum.IsDefined(item) ? item : null;

    private static string? SafeId(string? value, bool imdb)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32) return null;
        var digits = imdb && value.StartsWith("tt", StringComparison.Ordinal) ? value.AsSpan(2) : value.AsSpan();
        if (imdb && digits.Length == value.Length) return null;
        return digits.Length > 0 && digits.IndexOfAnyExceptInRange('0', '9') < 0 ? value : null;
    }

    private static string? SafeFileName(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (value.Length > 32768 || Sensitive.IsMatch(value)) return "[redacted]";
        try
        {
            var name = Path.GetFileName(value);
            if (name.Any(char.IsControl) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "[redacted]";
            return name.Length <= 160 ? name : name[..160];
        }
        catch { return "[redacted]"; }
    }

    private sealed record OwnedFile(FileInfo Info, DateOnly Day, int Sequence);

    private sealed class Entry
    {
        public string AppVersion { get; init; } = ActivityLog.AppVersion;
        public DateTimeOffset TimestampUtc { get; init; }
        public required string OperationId { get; init; }
        public string? ParentOperationId { get; init; }
        public LogAction Action { get; init; }
        public LogOutcome Outcome { get; init; }
        public double DurationMs { get; init; }
        public string? FileName { get; init; }
        public LogProvider? Provider { get; init; }
        public string? ProviderId { get; init; }
        public string? ImdbId { get; init; }
        public int? HttpStatus { get; init; }
        public long? Count { get; init; }
        public int? Added { get; init; }
        public int? Missing { get; init; }
        public int? Failed { get; init; }
        public double? ImdbRating { get; init; }
        public int? RottenTomatoesRating { get; init; }
        public int? MetacriticRating { get; init; }
        public RatingsFailureKind? RatingsFailure { get; init; }
        public MetadataProviderFailureKind? MetadataFailure { get; init; }
        public MetadataField[]? ChangedFields { get; init; }
        public bool? RatingsChanged { get; init; }
        public string? ErrorType { get; init; }
    }

    internal sealed class Operation : IDisposable
    {
        private readonly ActivityLog _owner;
        private int _disposed;
        private LogOutcome _outcome = LogOutcome.Failed;
        internal readonly Operation? Parent;
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly long Started = Stopwatch.GetTimestamp();
        internal readonly LogAction Action;
        internal readonly string? FileName;
        internal readonly LogProvider? Provider;
        internal string? ErrorType;
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal Operation(ActivityLog owner, Operation? parent, LogAction action, string? filePath,
            LogProvider? provider, string? providerId, string? imdbId)
        {
            _owner = owner;
            Parent = parent;
            Action = Enum.IsDefined(action) ? action : LogAction.Logging;
            FileName = SafeFileName(filePath);
            Provider = Defined(provider);
            ProviderId = providerId;
            ImdbId = imdbId;
        }

        public int? HttpStatus { get; set; }
        public int? Count { get; set; }
        public int? Added { get; set; }
        public int? Missing { get; set; }
        public int? Failed { get; set; }
        public double? ImdbRating { get; set; }
        public int? RottenTomatoesRating { get; set; }
        public int? MetacriticRating { get; set; }
        public RatingsFailureKind? RatingsFailure { get; set; }
        public MetadataProviderFailureKind? MetadataFailure { get; set; }
        public MetadataField[]? ChangedFields { get; set; }
        public bool? RatingsChanged { get; set; }
        public string? ProviderId { get; set; }
        public string? ImdbId { get; set; }
        public void Complete(LogOutcome outcome = LogOutcome.Success) =>
            _outcome = Enum.IsDefined(outcome) && outcome != LogOutcome.Started ? outcome : LogOutcome.Failed;

        public void Fail(Exception error)
        {
            _outcome = error is OperationCanceledException ? LogOutcome.Cancelled : LogOutcome.Failed;
            if (error is MetadataProviderException providerError) MetadataFailure = providerError.Kind;
            try { ErrorType = error.GetType().Name; }
            catch { /* Exception messages and stack traces are deliberately never read. */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _owner.Record(this, _outcome);
            if (_owner._current.Value == this) _owner._current.Value = Parent;
        }
    }
}
