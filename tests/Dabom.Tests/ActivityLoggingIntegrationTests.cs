using Dabom.Diagnostics;
using Dabom.Library;
using Dabom.Main;
using Dabom.Metadata;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;

namespace Dabom.Tests;

[TestClass]
public sealed class ActivityLoggingIntegrationTests
{
    [TestMethod]
    public void ScanLookupSaveAndPlayback_ProduceSafeCorrelatedLogs()
    {
        RunOnDispatcher(async () =>
        {
            var root = Directory.CreateTempSubdirectory("dabom-operation-flow-");
            try
            {
                var path = Path.Combine(root.FullName, "Resident.Evil.2026.mkv");
                await File.WriteAllTextAsync(path, string.Empty);
                var logs = Path.Combine(root.FullName, "logs");
                const string secret = "never-write-this-api-secret";
                var ratingCalls = 0;
                using (var log = new ActivityLog(logs))
                {
                    var store = new LibraryStore(root.FullName, log: log);
                    await store.LoadAsync(CancellationToken.None);
                    using var http = new HttpClient(new Handler(request =>
                    {
                        if (request.RequestUri!.Host == "api.themoviedb.org")
                            return Json("""{"results":[]}""");
                        Assert.AreEqual("www.omdbapi.com", request.RequestUri.Host);
                        return ++ratingCalls == 1
                            ? Json("""{"Response":"True","imdbID":"tt35538033","imdbRating":"N/A","Ratings":[],"Plot":"private response body"}""")
                            : Json("""{"Response":"False","Error":"Invalid API key!"}""");
                    }));
                    var tmdb = new TmdbMetadataProvider(http, () => secret) { Log = log };
                    var ratings = new OmdbRatingsClient(http, () => secret) { Log = log };
                    var service = new MetadataEnrichmentService(new MediaFilenameParser(), [tmdb], store, http, ratings);
                    var record = new VideoRecord
                    {
                        Title = "기존 제목", MediaType = MediaType.Movie,
                        MetadataStatus = MetadataStatus.Matched, ImdbId = "tt35538033",
                        ImdbRating = 7.5, RatingsFetched = true
                    };
                    var data = new LibraryData
                    {
                        Locations = [root.FullName], VideosByPath = new() { [path] = record }
                    };
                    var vm = new MainViewModel(store, new LibraryScanner(_ => null), data,
                        _ => throw new IOException("Authorization: Bearer " + secret),
                        () => DateTimeOffset.UtcNow, _ => 0, service);
                    await vm.ScanAsync();
                    vm.SelectedVideo = vm.Videos.Single();
                    var editor = vm.CreateMetadataEditor()!;
                    editor.SearchText = "https://example.invalid/?api_key=" + secret;
                    Assert.IsTrue(await editor.SearchAsync());
                    Assert.IsTrue(await editor.RefreshRatingsAsync());
                    editor.Title = "새 제목";
                    Assert.IsTrue(await editor.SaveAsync());
                    Assert.IsFalse(await editor.RefreshRatingsAsync());
                    await vm.PlayAsync(vm.SelectedVideo);
                    var poster = Path.Combine(root.FullName, "posters", "delete.png");
                    await File.WriteAllTextAsync(poster, "test");
                    store.DeletePoster("posters/delete.png");
                    Assert.IsFalse(File.Exists(poster));
                    var saved = (await store.LoadAsync(CancellationToken.None)).VideosByPath[path];
                    Assert.AreEqual("새 제목", saved.Title);
                    Assert.IsNull(saved.ImdbRating);
                }

                var text = string.Join("\n", Directory.GetFiles(logs, "*.jsonl").Select(File.ReadAllText));
                Assert.IsFalse(text.Contains(secret));
                Assert.IsFalse(text.Contains("private response body"));
                Assert.IsFalse(text.Contains("https://"));
                Assert.IsFalse(text.Contains("Authorization"));
                var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
                JsonElement Completed(string action) => rows.First(row =>
                    row.GetProperty("action").GetString() == action
                    && row.GetProperty("outcome").GetString() != "Started");
                Assert.AreEqual("Success", Completed("Scan").GetProperty("outcome").GetString());
                Assert.AreEqual(1, Completed("Scan").GetProperty("count").GetInt32());
                Assert.AreEqual("NotFound", Completed("MetadataSearch").GetProperty("outcome").GetString());
                Assert.AreEqual(200, Completed("MetadataHttp").GetProperty("httpStatus").GetInt32());
                var noRatings = rows.Single(row => row.GetProperty("action").GetString() == "RatingsHttp"
                    && row.GetProperty("outcome").GetString() == "NoRatings");
                Assert.AreEqual(200, noRatings.GetProperty("httpStatus").GetInt32());
                Assert.AreEqual("tt35538033", noRatings.GetProperty("imdbId").GetString());
                Assert.IsTrue(rows.Any(row => row.GetProperty("operationId").GetString()
                    == noRatings.GetProperty("parentOperationId").GetString()));
                Assert.IsTrue(rows.Any(row => row.GetProperty("action").GetString() == "RatingsHttp"
                    && row.TryGetProperty("ratingsFailure", out var failure) && failure.GetString() == "Authentication"));
                var metadataSave = Completed("MetadataSave");
                Assert.IsTrue(metadataSave.GetProperty("changedFields").EnumerateArray().Any(x => x.GetString() == "Title"));
                Assert.IsTrue(metadataSave.GetProperty("ratingsChanged").GetBoolean());
                Assert.AreEqual("IOException", Completed("Playback").GetProperty("errorType").GetString());
                Assert.AreEqual("Success", Completed("DeleteFile").GetProperty("outcome").GetString());
            }
            finally { root.Delete(true); }
        });
    }

    [TestMethod]
    public async Task FailedLibrarySave_LogsOnlyErrorTypeAndPreservesOriginalFailure()
    {
        var root = Directory.CreateTempSubdirectory("dabom-operation-failure-");
        try
        {
            var failure = new IOException("apikey=must-not-be-recorded");
            using (var log = new ActivityLog(Path.Combine(root.FullName, "logs")))
            {
                var store = new LibraryStore(root.FullName,
                    commit: (_, _, _) => Task.FromException(failure), log: log);
                var observed = await Assert.ThrowsExceptionAsync<IOException>(() => store.SaveAsync(new LibraryData()));
                Assert.AreSame(failure, observed);
            }
            var text = string.Join("\n", Directory.GetFiles(Path.Combine(root.FullName, "logs"), "*.jsonl").Select(File.ReadAllText));
            Assert.IsFalse(text.Contains("must-not-be-recorded"));
            Assert.IsTrue(text.Contains("IOException"));
            Assert.IsTrue(text.Contains("Failed"));
        }
        finally { root.Delete(true); }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }
    private static void RunOnDispatcher(Func<Task> action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await action(); }
                catch (Exception error) { failure = error; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
