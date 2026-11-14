using Dabom.Diagnostics;
using Dabom.Library;
using Dabom.Metadata;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dabom.Tests;

[TestClass]
public sealed class ActivityLogTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-14T12:00:00Z");

    [TestMethod]
    public async Task Operations_WriteJsonLinesWithParentAndSafeStructuredFields()
    {
        using var folder = new LogFolder();
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            using var parent = log.Begin(LogAction.Scan, @"C:\private\영화.mkv");
            await Task.Yield();
            using (var child = log.Begin(LogAction.RatingsLookup, provider: LogProvider.Omdb,
                       providerId: "123", imdbId: "tt1234567"))
            {
                child.HttpStatus = 200;
                child.ImdbRating = 8.7;
                child.RottenTomatoesRating = 91;
                child.ChangedFields = [MetadataField.Title];
                child.RatingsChanged = true;
                child.Complete();
            }
            parent.Count = 1;
            parent.Complete();
        }

        var entries = folder.Entries();
        Assert.AreEqual(4, entries.Length);
        var parentStart = entries.Single(e => e.GetProperty("action").GetString() == "Scan" &&
            e.GetProperty("outcome").GetString() == "Started");
        var childEnd = entries.Single(e => e.GetProperty("action").GetString() == "RatingsLookup" &&
            e.GetProperty("outcome").GetString() == "Success");
        Assert.AreEqual(parentStart.GetProperty("operationId").GetString(), childEnd.GetProperty("parentOperationId").GetString());
        Assert.AreEqual("영화.mkv", parentStart.GetProperty("fileName").GetString());
        Assert.AreEqual(Now, childEnd.GetProperty("timestampUtc").GetDateTimeOffset());
        Assert.IsFalse(string.IsNullOrEmpty(childEnd.GetProperty("appVersion").GetString()));
        Assert.IsTrue(childEnd.GetProperty("durationMs").GetDouble() >= 0);
        Assert.AreEqual(8.7, childEnd.GetProperty("imdbRating").GetDouble());
        Assert.AreEqual("Title", childEnd.GetProperty("changedFields")[0].GetString());
        Assert.IsTrue(childEnd.GetProperty("ratingsChanged").GetBoolean());
        var bytes = File.ReadAllBytes(Directory.GetFiles(folder.Path).Single());
        Assert.IsFalse(bytes.Take(3).SequenceEqual(new byte[] { 0xef, 0xbb, 0xbf }));
    }

    [TestMethod]
    public void FailAndUncompletedOperation_NeverExposeExceptionOrCredentialText()
    {
        using var folder = new LogFolder();
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            using (var operation = log.Begin(LogAction.MetadataHttp,
                       "https://host/movie.mkv?api_key=TOP_SECRET", providerId: "token=TOP_SECRET", imdbId: "tt123?key=TOP_SECRET"))
            {
                operation.Fail(new InvalidOperationException("Authorization: Bearer TOP_SECRET",
                    new Exception("private body TOP_SECRET")));
            }
            using (var operation = log.Begin(LogAction.Playback)) { }
        }
        var text = string.Join("", Directory.GetFiles(folder.Path).Select(File.ReadAllText));
        foreach (var secret in new[] { "TOP_SECRET", "Authorization", "https://", "private body", "stackTrace", "message" })
            Assert.IsFalse(text.Contains(secret, StringComparison.OrdinalIgnoreCase), secret);
        var endings = folder.Entries().Where(e => e.GetProperty("outcome").GetString() != "Started").ToArray();
        Assert.AreEqual(2, endings.Length);
        Assert.IsTrue(endings.All(e => e.GetProperty("outcome").GetString() == "Failed"));
        Assert.AreEqual("InvalidOperationException", endings[0].GetProperty("errorType").GetString());
    }

    [TestMethod]
    public void Retention_RemovesOnlyOwnFilesOlderThanInclusiveSevenDayWindow()
    {
        using var folder = new LogFolder();
        var old = System.IO.Path.Combine(folder.Path, "dabom-activity-20261107-000000.jsonl");
        var boundary = System.IO.Path.Combine(folder.Path, "dabom-activity-20261108-000000.jsonl");
        File.WriteAllText(old, "old");
        File.WriteAllText(boundary, "retained");
        var unrelated = new[] { "notes.jsonl", "dabom-activity-20261107-x.jsonl", "dabom-activity-20261301-000000.jsonl", "dabom-activity-20261107-000000.jsonl.backup" };
        foreach (var name in unrelated) File.WriteAllText(System.IO.Path.Combine(folder.Path, name), "keep");
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            using var operation = log.Begin(LogAction.AppStart);
            operation.Complete();
        }
        Assert.IsFalse(File.Exists(old));
        Assert.IsTrue(File.Exists(boundary));
        foreach (var name in unrelated) Assert.IsTrue(File.Exists(System.IO.Path.Combine(folder.Path, name)), name);
    }

    [TestMethod]
    public void Fail_ClassifiesCancellationAndMetadataProviderFailureWithoutMessages()
    {
        using var folder = new LogFolder();
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            using (var operation = log.Begin(LogAction.Scan))
                operation.Fail(new OperationCanceledException("PRIVATE cancellation"));
            using (var operation = log.Begin(LogAction.MetadataDetails))
                operation.Fail(new MetadataProviderException(MetadataProviderFailureKind.Authentication, "PRIVATE API key"));
        }
        var entries = folder.Entries();
        Assert.AreEqual("Cancelled", entries.Single(e => e.TryGetProperty("errorType", out var type) &&
            type.GetString() == "OperationCanceledException").GetProperty("outcome").GetString());
        var metadata = entries.Single(e => e.TryGetProperty("errorType", out var type) &&
            type.GetString() == "MetadataProviderException");
        Assert.AreEqual("Failed", metadata.GetProperty("outcome").GetString());
        Assert.AreEqual("Authentication", metadata.GetProperty("metadataFailure").GetString());
        Assert.IsFalse(string.Join("", entries.Select(e => e.GetRawText())).Contains("PRIVATE", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SmallCapacity_RollsAndRemovesOldestFilesBeforeAppending()
    {
        using var folder = new LogFolder();
        var oldest = System.IO.Path.Combine(folder.Path, "dabom-activity-20261108-000000.jsonl");
        File.WriteAllBytes(oldest, new byte[2800]);
        using (var log = new ActivityLog(folder.Path, () => Now, maxBytes: 4000))
            for (var i = 0; i < 40; i++)
            {
                using var operation = log.Begin(LogAction.LibrarySave);
                operation.Count = i;
                operation.Complete();
            }
        var files = Directory.GetFiles(folder.Path).Select(p => new FileInfo(p)).ToArray();
        Assert.IsFalse(File.Exists(oldest));
        Assert.IsTrue(files.Sum(f => f.Length) <= 4000);
        Assert.IsTrue(files.All(f => f.Length <= 4000));
        Assert.IsTrue(files.Any(f => !f.Name.EndsWith("-000000.jsonl", StringComparison.Ordinal)));
        Assert.IsTrue(folder.Entries().Length > 0);
    }

    [TestMethod]
    public void FullSizeSegment_RollsAtFiveMillionBytes()
    {
        using var folder = new LogFolder();
        var segment = System.IO.Path.Combine(folder.Path, "dabom-activity-20261114-000000.jsonl");
        using (var stream = File.Create(segment)) stream.SetLength(4_999_999);
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            using var operation = log.Begin(LogAction.AppExit);
            operation.Complete();
        }
        Assert.AreEqual(4_999_999, new FileInfo(segment).Length);
        Assert.IsTrue(Directory.GetFiles(folder.Path).Select(p => new FileInfo(p)).All(f => f.Length <= 5_000_000));
        Assert.IsTrue(File.Exists(System.IO.Path.Combine(folder.Path, "dabom-activity-20261114-000001.jsonl")));
    }

    [TestMethod]
    public void ConcurrentRecorders_AppendCompleteLinesAndDrainOnDispose()
    {
        using var folder = new LogFolder();
        using (var first = new ActivityLog(folder.Path, () => Now))
        using (var second = new ActivityLog(folder.Path, () => Now))
            Parallel.For(0, 100, i =>
            {
                using var operation = (i % 2 == 0 ? first : second).Begin(LogAction.LibraryLoad);
                operation.Count = i;
                operation.Complete();
            });
        var entries = folder.Entries();
        Assert.AreEqual(200, entries.Length);
        Assert.AreEqual(100, entries.Where(e => e.GetProperty("outcome").GetString() == "Success")
            .Select(e => e.GetProperty("operationId").GetString()).Distinct().Count());
    }

    [TestMethod]
    public void UnwritableDirectory_DoesNotThrowOrPreventOperationCompletion()
    {
        using var folder = new LogFolder();
        var blocked = System.IO.Path.Combine(folder.Path, "file");
        File.WriteAllText(blocked, "preserve");
        var elapsed = Stopwatch.StartNew();
        using (var log = new ActivityLog(blocked, () => Now))
        {
            using var operation = log.Begin(LogAction.LibrarySave);
            operation.Complete();
        }
        Assert.AreEqual("preserve", File.ReadAllText(blocked));
        Assert.IsTrue(elapsed.Elapsed < TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public void InputSanitizing_RejectsCredentialsAndInvalidIdsAndBoundsFileName()
    {
        using var folder = new LogFolder();
        using (var log = new ActivityLog(folder.Path, () => Now))
        {
            foreach (var path in new[] { @"C:\api_key=PRIVATE\movie.mkv", "Bearer PRIVATE.mkv", "movie\nPRIVATE.mkv", "sk-proj-PRIVATE_VALUE.mkv" })
            {
                using var operation = log.Begin(LogAction.Playback, path);
                operation.ProviderId = "https://host/PRIVATE";
                operation.ImdbId = "tt12&secret=PRIVATE";
                operation.Complete();
            }
            using var longName = log.Begin(LogAction.Playback, new string('a', 500) + ".mkv");
            longName.Complete();
        }
        var entries = folder.Entries();
        Assert.IsFalse(string.Join("", entries.Select(e => e.GetRawText())).Contains("PRIVATE", StringComparison.Ordinal));
        Assert.IsTrue(entries.All(e => e.GetProperty("fileName").GetString()!.Length <= 160));
        Assert.IsTrue(entries.All(e => !e.TryGetProperty("providerId", out _) && !e.TryGetProperty("imdbId", out _)));
    }

    [TestMethod]
    public void Overflow_WritesSafeDroppedCountAfterWriterResumes()
    {
        using var folder = new LogFolder();
        // Hold the documented per-directory lock to make bounded-queue pressure deterministic.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.Path.ToUpperInvariant())));
        using var blocker = new Mutex(false, "Dabom.ActivityLog." + key);
        Assert.IsTrue(blocker.WaitOne(TimeSpan.FromSeconds(1)));
        using var log = new ActivityLog(folder.Path, () => Now);
        try
        {
            for (var i = 0; i < 2000; i++)
            {
                using var operation = log.Begin(LogAction.LibrarySave);
                operation.Complete();
            }
        }
        finally { blocker.ReleaseMutex(); }
        log.Dispose();
        var entries = folder.Entries();
        var dropped = entries.Where(e => e.GetProperty("outcome").GetString() == "Dropped").ToArray();
        Assert.IsTrue(dropped.Length > 0);
        Assert.IsTrue(dropped.All(e => e.GetProperty("action").GetString() == "Logging" && e.GetProperty("count").GetInt64() > 0));
        Assert.AreEqual(4000L, entries.LongCount(e => e.GetProperty("outcome").GetString() != "Dropped") +
            dropped.Sum(e => e.GetProperty("count").GetInt64()));
    }

    [TestMethod]
    public void ConcurrentRecorders_WithCapacityLimitKeepTotalWithinLimit()
    {
        using var folder = new LogFolder();
        using (var first = new ActivityLog(folder.Path, () => Now, 6000))
        using (var second = new ActivityLog(folder.Path, () => Now, 6000))
            Parallel.For(0, 100, i =>
            {
                using var operation = (i % 2 == 0 ? first : second).Begin(LogAction.LibrarySave);
                operation.Count = i;
                operation.Complete();
            });
        Assert.IsTrue(Directory.GetFiles(folder.Path).Sum(p => new FileInfo(p).Length) <= 6000);
        Assert.IsTrue(folder.Entries().Length > 0);
    }

    private sealed class LogFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("dabom-activity-tests-").FullName;
        public JsonElement[] Entries() => Directory.GetFiles(Path, "*.jsonl").Order()
            .SelectMany(File.ReadAllLines).Where(line => line.Length > 0)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        public void Dispose() => Directory.Delete(Path, true);
    }
}
