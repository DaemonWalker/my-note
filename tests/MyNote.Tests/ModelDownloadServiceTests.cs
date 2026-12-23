using System.Diagnostics;
using System.Net;
using MyNote.Infrastructure;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

[CollectionDefinition("OnlineModelDownloadExclusive", DisableParallelization = true)]
public sealed class OnlineModelDownloadExclusiveCollection;

[Collection("OnlineModelDownloadExclusive")]
public sealed class ModelDownloadServiceTests
{
    private static byte[] MakeBytes(int size, int seed = 7)
    {
        var bytes = new byte[size];
        var rng = new Random(seed);
        rng.NextBytes(bytes);
        return bytes;
    }

    private static ModelFileSpec SpecFor(string local, string remote, byte[] content)
        => new(local, remote, content.Length, TestModelPaths.ComputeSha256Hex(content));

    [Fact]
    public void Manifest_ContainsPinnedFiveFiles_Revisions_AndSourceOrder()
    {
        var m = ModelManifest.BgeSmallZhV15;
        Assert.Equal(5, m.Files.Count);

        Assert.Equal("model.onnx", m.Files[0].LocalFileName);
        Assert.Equal("onnx/model.onnx", m.Files[0].RemoteRelativePath);
        Assert.Equal(94_851_877, m.Files[0].ExpectedSize);
        Assert.Equal("69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a", m.Files[0].Sha256);
        Assert.True(m.Files[0].SupportsResume);

        Assert.Equal(109_540, m.Files[1].ExpectedSize);
        Assert.Equal("45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c", m.Files[1].Sha256);
        Assert.False(m.Files[1].SupportsResume);

        Assert.Equal(367, m.Files[2].ExpectedSize);
        Assert.Equal("e6f3b96db926a37d4039995fbf5ad17de158dfb8f6343d607e4dbaad18d75f5a", m.Files[2].Sha256);
        Assert.Equal(125, m.Files[3].ExpectedSize);
        Assert.Equal("b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3", m.Files[3].Sha256);
        Assert.Equal(716, m.Files[4].ExpectedSize);
        Assert.Equal("d4193ead3a810fd694fa8a31d7fc72fbaebc0668b603e398734bf2f6538ff42f", m.Files[4].Sha256);
        Assert.All(m.Files.Skip(1), f => Assert.False(f.SupportsResume));

        Assert.Contains(ModelManifest.ModelScopeRevision, ModelManifest.ModelScopeBaseUrl);
        Assert.DoesNotContain("/resolve/master/", ModelManifest.ModelScopeBaseUrl);
        Assert.DoesNotContain("/resolve/main/", ModelManifest.HfMirrorBaseUrl);

        var defaultSources = ModelManifest.BuildSourceBaseUrls("");
        Assert.Equal(2, defaultSources.Count);
        Assert.Equal(ModelManifest.ModelScopeBaseUrl.TrimEnd('/'), defaultSources[0]);
        Assert.Equal(ModelManifest.HfMirrorBaseUrl.TrimEnd('/'), defaultSources[1]);

        var withCustom = ModelManifest.BuildSourceBaseUrls("  https://mirror.example.com/root/  ");
        Assert.Equal(3, withCustom.Count);
        Assert.Equal("https://mirror.example.com/root", withCustom[2]);
        Assert.Equal("https://mirror.example.com/root/onnx/model.onnx",
            ModelManifest.BuildFileUrl(withCustom[2], "onnx/model.onnx"));
    }

    [Fact]
    public async Task IntegrityChecker_ClassifiesMissingSizeHashAndPassed_Streaming()
    {
        TestModelPaths.CreateCaseTempDir("mynote-integrity", out string dir);
        try
        {
            byte[] good = MakeBytes(4096, 1);
            byte[] wrongHashSameLen = MakeBytes(4096, 2);
            ModelFileSpec goodSpec = SpecFor("good.bin", "good.bin", good);
            ModelFileSpec missingSpec = SpecFor("missing.bin", "missing.bin", MakeBytes(100));
            ModelFileSpec sizeSpec = SpecFor("size.bin", "size.bin", MakeBytes(2048, 3));
            ModelFileSpec hashSpec = SpecFor("hash.bin", "hash.bin", wrongHashSameLen);

            await File.WriteAllBytesAsync(Path.Combine(dir, "good.bin"), good);
            await File.WriteAllBytesAsync(Path.Combine(dir, "size.bin"), MakeBytes(999, 3));
            await File.WriteAllBytesAsync(Path.Combine(dir, "hash.bin"), MakeBytes(4096, 99));

            var manifest = new ModelManifest(new[] { goodSpec, missingSpec, sizeSpec, hashSpec });
            ModelIntegrityReport report = await ModelIntegrityChecker.CheckAsync(dir, manifest);

            Assert.False(report.IsComplete);
            Assert.Equal(ModelFileStatus.Passed, report.Results[0].Status);
            Assert.Equal(ModelFileStatus.Missing, report.Results[1].Status);
            Assert.Equal(ModelFileStatus.SizeMismatch, report.Results[2].Status);
            Assert.Equal(ModelFileStatus.HashMismatch, report.Results[3].Status);
            Assert.Equal(3, report.InvalidFiles.Count);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CompleteFiles_ZeroNetworkRequests_AndTargetTimestampsUntouched()
    {
        TestModelPaths.CreateCaseTempDir("mynote-zero-net", out string dir);
        await using var server = new FakeHttpServer();
        try
        {
            var manifest = new ModelManifest(new[]
            {
                SpecFor("a.txt", "a.txt", MakeBytes(500, 10)),
                SpecFor("model.onnx", "onnx/model.onnx", MakeBytes(1200, 11))
            });
            foreach (ModelFileSpec spec in manifest.Files)
            {
                byte[] content = MakeBytes((int)spec.ExpectedSize, spec.LocalFileName == "a.txt" ? 10 : 11);
                await File.WriteAllBytesAsync(Path.Combine(dir, spec.LocalFileName), content);
            }

            server.Handler = _ => new FakeHttpResponse { StatusCode = 500, Body = new byte[] { 1 } };
            DateTime before = File.GetLastWriteTimeUtc(Path.Combine(dir, "a.txt"));
            using var client = new HttpClient();
            using var service = new ModelDownloadService(manifest: manifest, httpClient: client, fixedSourceBaseUrls: new[] { server.BaseUrl });

            ModelDownloadResult result = await service.DownloadMissingAsync(dir);

            Assert.True(result.Succeeded);
            Assert.Empty(result.DownloadedFiles);
            Assert.Empty(server.Requests);
            Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(dir, "a.txt")));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Http200_DownloadsToTemp_ThenAtomicallyReplacesCorruptedTarget()
    {
        TestModelPaths.CreateCaseTempDir("mynote-atomic", out string dir);
        await using var server = new FakeHttpServer();
        string target = Path.Combine(dir, "vocab.txt");
        byte[] goodContent = MakeBytes(80_000, 21);
        var spec = SpecFor("vocab.txt", "vocab.txt", goodContent);
        var manifest = new ModelManifest(new[] { spec });
        byte[] oldCorrupt = MakeBytes(1000, 99);

        var midPointReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await File.WriteAllBytesAsync(target, oldCorrupt);

            server.Handler = _ =>
            {
                var r = new FakeHttpResponse
                {
                    StatusCode = 200,
                    Headers = { ["Content-Length"] = goodContent.Length.ToString() },
                    WriteBodyAsync = async (stream, ct) =>
                    {
                        await stream.WriteAsync(goodContent.AsMemory(0, 20_000), ct);
                        await stream.FlushAsync(ct);
                        midPointReached.TrySetResult();
                        await Task.Delay(500, ct);
                        await stream.WriteAsync(goodContent.AsMemory(20_000), ct);
                    }
                };
                return r;
            };

            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            Task<ModelDownloadResult> downloadTask = service.DownloadMissingAsync(dir);

            await midPointReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(80);
            Assert.True(File.Exists(target));
            Assert.Equal(oldCorrupt, await File.ReadAllBytesAsync(target));

            ModelDownloadResult result = await downloadTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(result.Succeeded);
            Assert.Equal(goodContent, await File.ReadAllBytesAsync(target));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly));
            Assert.Empty(Directory.GetFiles(dir, "*.part", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Range206_AppendsToExistingPart_AndVerifiesFinalHash()
    {
        TestModelPaths.CreateCaseTempDir("mynote-206", out string dir);
        await using var server = new FakeHttpServer();
        try
        {
            byte[] body = MakeBytes(11 * 1024 * 1024 + 123, 31);
            var spec = SpecFor("model.onnx", "onnx/model.onnx", body);
            var manifest = new ModelManifest(new[] { spec });
            int existing = 2 * 1024 * 1024 + 77;
            await File.WriteAllBytesAsync(Path.Combine(dir, "model.onnx.part"), body.AsSpan(0, existing).ToArray());

            server.Handler = req =>
            {
                string? range = req.GetHeader("Range");
                Assert.Equal($"bytes={existing}-", range);
                int from = int.Parse(range!.Substring("bytes=".Length, range.Length - "bytes=".Length - 1));
                byte[] slice = body.AsSpan(from).ToArray();
                return new FakeHttpResponse
                {
                    StatusCode = 206,
                    Headers =
                    {
                        ["Content-Range"] = $"bytes {from}-{body.Length - 1}/{body.Length}",
                        ["Content-Length"] = slice.Length.ToString()
                    },
                    Body = slice
                };
            };

            var progresses = new List<ModelDownloadProgress>();
            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            ModelDownloadResult result = await service.DownloadMissingAsync(dir, new SynchronousProgress<ModelDownloadProgress>(progresses.Add));

            Assert.True(result.Succeeded);
            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(dir, "model.onnx")));
            Assert.False(File.Exists(Path.Combine(dir, "model.onnx.part")));
            Assert.Single(server.Requests);
            Assert.NotEmpty(progresses);
            Assert.Contains(progresses, p => p.CurrentFileDownloadedBytes > existing && p.CurrentFileDownloadedBytes < body.Length);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task RangeIgnoredBy200_OverwritesTempFileFromScratch()
    {
        TestModelPaths.CreateCaseTempDir("mynote-200-fallback", out string dir);
        await using var server = new FakeHttpServer();
        try
        {
            byte[] body = MakeBytes(11 * 1024 * 1024, 41);
            var spec = SpecFor("model.onnx", "onnx/model.onnx", body);
            var manifest = new ModelManifest(new[] { spec });
            byte[] garbagePart = MakeBytes(3 * 1024 * 1024, 1234);
            await File.WriteAllBytesAsync(Path.Combine(dir, "model.onnx.part"), garbagePart);

            server.Handler = req => new FakeHttpResponse { StatusCode = 200, Body = body };

            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            ModelDownloadResult result = await service.DownloadMissingAsync(dir);

            Assert.True(result.Succeeded);
            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(dir, "model.onnx")));
            Assert.Equal("bytes=3145728-", server.Requests.Single().GetHeader("Range"));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task OversizedPart_AndInvalid206Start_AreDiscardedAndRestartedFromZero()
    {
        TestModelPaths.CreateCaseTempDir("mynote-oversized", out string dir);
        await using var server = new FakeHttpServer();
        try
        {
            byte[] body = MakeBytes(11 * 1024 * 1024 + 500, 51);
            var spec = SpecFor("model.onnx", "onnx/model.onnx", body);
            var manifest = new ModelManifest(new[] { spec });

            await File.WriteAllBytesAsync(Path.Combine(dir, "model.onnx.part"), MakeBytes(body.Length + 100, 77));
            int calls = 0;
            server.Handler = req =>
            {
                calls++;
                if (calls == 1)
                {
                    Assert.Null(req.GetHeader("Range"));
                }

                return new FakeHttpResponse { StatusCode = 200, Body = body };
            };
            using (var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl }))
            {
                await service.DownloadMissingAsync(dir);
            }

            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(dir, "model.onnx")));
            File.Delete(Path.Combine(dir, "model.onnx"));

            int existing = 1024;
            await File.WriteAllBytesAsync(Path.Combine(dir, "model.onnx.part"), body.AsSpan(0, existing).ToArray());
            int reqIndex = 0;
            server.Handler = req =>
            {
                reqIndex++;
                if (reqIndex == 1)
                {
                    Assert.Equal("bytes=1024-", req.GetHeader("Range"));
                    return new FakeHttpResponse
                    {
                        StatusCode = 206,
                        Headers = { ["Content-Range"] = $"bytes 0-{body.Length - 1}/{body.Length}" },
                        Body = body
                    };
                }

                Assert.Null(req.GetHeader("Range"));
                return new FakeHttpResponse { StatusCode = 200, Body = body };
            };

            using (var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl }))
            {
                await service.DownloadMissingAsync(dir);
            }

            Assert.Equal(2, reqIndex);
            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(dir, "model.onnx")));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CorruptedContentOrWrongLength_TriesAllSources_PreservesTargetAndContext()
    {
        TestModelPaths.CreateCaseTempDir("mynote-bad-hash", out string dir);
        await using var server1 = new FakeHttpServer();
        await using var server2 = new FakeHttpServer();
        string target = Path.Combine(dir, "vocab.txt");
        try
        {
            byte[] expected = MakeBytes(50_000, 61);
            var spec = SpecFor("vocab.txt", "vocab.txt", expected);
            var manifest = new ModelManifest(new[] { spec });
            byte[] originalTarget = MakeBytes(77, 62);
            await File.WriteAllBytesAsync(target, originalTarget);

            server1.Handler = _ => new FakeHttpResponse { StatusCode = 200, Body = MakeBytes(50_000, 63) };
            server2.Handler = _ => new FakeHttpResponse { StatusCode = 200, Body = MakeBytes(12_345, 64) };

            using var service = new ModelDownloadService(
                manifest: manifest,
                fixedSourceBaseUrls: new[] { server1.BaseUrl, server2.BaseUrl });
            var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => service.DownloadMissingAsync(dir));

            Assert.Contains("下载失败", ex.Message);
            Assert.Equal(2, ex.SourceErrors.Count);
            Assert.Equal(originalTarget, await File.ReadAllBytesAsync(target));
            Assert.Single(server1.Requests);
            Assert.Single(server2.Requests);
            Assert.All(server1.Requests.Concat(server2.Requests), r => Assert.Null(r.GetHeader("Range")));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task PrimarySourceFails_FallsBackToSecondaryAutomatically()
    {
        TestModelPaths.CreateCaseTempDir("mynote-fallback", out string dir);
        await using var primary = new FakeHttpServer();
        await using var backup = new FakeHttpServer();
        try
        {
            byte[] content = MakeBytes(20_000, 71);
            var manifest = new ModelManifest(new[] { SpecFor("config.json", "config.json", content) });
            primary.Handler = _ => new FakeHttpResponse { StatusCode = 503, Body = new byte[] { 1, 2 } };
            backup.Handler = _ => new FakeHttpResponse { StatusCode = 200, Body = content };

            using var service = new ModelDownloadService(
                manifest: manifest,
                fixedSourceBaseUrls: new[] { primary.BaseUrl, backup.BaseUrl });
            ModelDownloadResult result = await service.DownloadMissingAsync(dir);

            Assert.True(result.Succeeded);
            Assert.Single(primary.Requests);
            Assert.Single(backup.Requests);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(dir, "config.json")));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task Cancellation_StopsBackgroundWrites_KeepsPart_AndRetryResumes()
    {
        TestModelPaths.CreateCaseTempDir("mynote-cancel", out string dir);
        await using var server = new FakeHttpServer();
        try
        {
            byte[] body = MakeBytes(11 * 1024 * 1024, 81);
            var spec = SpecFor("model.onnx", "onnx/model.onnx", body);
            var manifest = new ModelManifest(new[] { spec });
            int requestCount = 0;

            server.Handler = req =>
            {
                int myRequest = Interlocked.Increment(ref requestCount);
                string? range = req.GetHeader("Range");
                long from = 0;
                int status = 200;
                var respHeaders = new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(range) && long.TryParse(range.Substring("bytes=".Length, range.Length - "bytes=".Length - 1), out long rFrom))
                {
                    from = rFrom;
                    status = 206;
                    respHeaders["Content-Range"] = $"bytes {from}-{body.Length - 1}/{body.Length}";
                }

                byte[] remaining = body.AsSpan((int)from).ToArray();
                respHeaders["Content-Length"] = remaining.Length.ToString();
                return new FakeHttpResponse
                {
                    StatusCode = status,
                    Headers = respHeaders.ToDictionary(kv => kv.Key, kv => kv.Value),
                    WriteBodyAsync = async (stream, ct) =>
                    {
                        if (myRequest == 1)
                        {
                            await stream.WriteAsync(remaining.AsMemory(0, 262144), ct);
                            await stream.FlushAsync(ct);
                            await Task.Delay(TimeSpan.FromSeconds(15), ct);
                        }
                        else
                        {
                            await stream.WriteAsync(remaining, ct);
                        }
                    }
                };
            };

            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            using var cts = new CancellationTokenSource();
            Task<ModelDownloadResult> task = service.DownloadMissingAsync(dir, cancellationToken: cts.Token);

            string partPath = Path.Combine(dir, "model.onnx.part");
            try
            {
                await TestWait.UntilAsync(() => File.Exists(partPath) && new FileInfo(partPath).Length >= 262144, TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                long lenAtTimeout = File.Exists(partPath) ? new FileInfo(partPath).Length : -1;
                throw new TimeoutException($"等待 .part 写入超时：exists={File.Exists(partPath)} len={lenAtTimeout} taskStatus={task.Status} requests={server.Requests.Count} ranges={string.Join(";", server.Requests.Select(r => r.GetHeader("Range") ?? "none"))}");
            }
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            Assert.False(File.Exists(Path.Combine(dir, "model.onnx")));
            long partSizeAfterCancel = new FileInfo(partPath).Length;
            await Task.Delay(400);
            Assert.Equal(partSizeAfterCancel, new FileInfo(partPath).Length);
            Assert.True(partSizeAfterCancel < body.Length);

            ModelDownloadResult retry = await service.DownloadMissingAsync(dir);
            Assert.True(retry.Succeeded);
            Assert.Equal(body, await File.ReadAllBytesAsync(Path.Combine(dir, "model.onnx")));
            Assert.True(server.Requests.Count >= 2);
            Assert.Contains(server.Requests.Skip(1), r => r.GetHeader("Range") != null);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    [Trait("Category", "RequiresModel")]
    [Trait("Category", "OnlineModelDownload")]
    public async Task RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork()
    {
        string repoRoot = TestModelPaths.FindRepoRoot();
        string baselineDir = Path.Combine(repoRoot, "models", "bge-small-zh-v1.5");
        var manifest = ModelManifest.BgeSmallZhV15;
        string modelPath = Path.Combine(baselineDir, "model.onnx");
        string backupPath = Path.Combine(Path.GetTempPath(), $"mynote-real-model-backup-{Guid.NewGuid():N}.onnx");

        ModelIntegrityReport before = await ModelIntegrityChecker.CheckAsync(baselineDir, manifest);
        Assert.True(before.IsComplete, "开发基准目录 5 个正式模型文件应已齐全且通过校验");

        var counter = new CountingHttpMessageHandler(new HttpClientHandler());
        using var httpClient = new HttpClient(counter) { Timeout = TimeSpan.FromMinutes(5) };
        using var service = new ModelDownloadService(httpClient: httpClient, manifest: manifest);
        ModelIntegrityReport after;

        try
        {
            File.Move(modelPath, backupPath);
            ModelDownloadResult download = await service.DownloadMissingAsync(baselineDir);

            Assert.True(download.Succeeded);
            Assert.Equal(new[] { "model.onnx" }, download.DownloadedFiles);
            Assert.True(counter.Requests > 0);
            Assert.Contains(counter.RequestedUrls, u => u.Contains($"resolve/{ModelManifest.ModelScopeRevision}/onnx/model.onnx", StringComparison.Ordinal));
            after = await ModelIntegrityChecker.CheckAsync(baselineDir, manifest);
            Assert.True(after.IsComplete);
            Assert.Equal(94_851_877, new FileInfo(modelPath).Length);

            counter.Reset();
            ModelDownloadResult reuse = await service.DownloadMissingAsync(baselineDir);
            Assert.True(reuse.Succeeded);
            Assert.Empty(reuse.DownloadedFiles);
            Assert.Equal(0, counter.Requests);
        }
        finally
        {
            if (!File.Exists(modelPath) && File.Exists(backupPath))
            {
                File.Move(backupPath, modelPath);
            }

            File.Delete(backupPath);
            after = await ModelIntegrityChecker.CheckAsync(baselineDir, manifest);
            Assert.True(after.IsComplete, "测试结束后开发基准目录模型必须保持完整");
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }

    private sealed class CountingHttpMessageHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _count;
        private readonly List<string> _urls = new();

        public int Requests => Volatile.Read(ref _count);
        public IReadOnlyList<string> RequestedUrls { get { lock (_urls) { return _urls.ToList(); } } }

        public void Reset()
        {
            Volatile.Write(ref _count, 0);
            lock (_urls) _urls.Clear();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            lock (_urls) _urls.Add(request.RequestUri?.ToString() ?? string.Empty);
            return base.SendAsync(request, cancellationToken);
        }
    }
}

internal static class TestWait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > timeout)
            {
                throw new TimeoutException("等待条件超时。");
            }

            await Task.Delay(50);
        }
    }
}
