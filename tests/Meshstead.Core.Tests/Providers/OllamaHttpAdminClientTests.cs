using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.Providers;

namespace Meshstead.Core.Tests.Providers;

public class OllamaHttpAdminClientTests
{
    private static readonly Uri BaseUri = new("http://localhost:11434/ollama");

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : IOllamaTransport, IDisposable
    {
        private readonly HttpMessageInvoker _invoker = new(new DelegateHandler(handler), disposeHandler: true);
        public HttpMessageInvoker Create() => _invoker;
        public void Dispose() => _invoker.Dispose();

        private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn)
            : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                fn(request, cancellationToken);
        }
    }

    private sealed class LyingLengthStreamContent(byte[] data, long declaredLength) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new MemoryStream(data));

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }
    }

    private sealed class SlowStream(TimeSpan delayPerRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayPerRead, cancellationToken);
            return 0;
        }
    }

    private sealed class GatedNdjsonStream(byte[] firstFrame, byte[] finalFrame, Task release) : Stream
    {
        private int _stage;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stage == 0)
            {
                _stage = 1;
                firstFrame.CopyTo(buffer);
                return firstFrame.Length;
            }

            if (_stage == 1)
            {
                await release.WaitAsync(cancellationToken);
                _stage = 2;
                finalFrame.CopyTo(buffer);
                return finalFrame.Length;
            }

            return 0;
        }
    }

    private sealed class ThrowingReadContent(long declaredLength) : HttpContent
    {
        public bool ReadAttempted { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            ReadAttempted = true;
            throw new InvalidOperationException("Body stream should not be read when Content-Length exceeds limit.");
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            ReadAttempted = true;
            throw new InvalidOperationException("Body stream should not be read when Content-Length exceeds limit.");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }
    }

    [Fact]
    public void sanitizer_scrubs_before_truncation_and_strips_control_and_html()
    {
        const string secret = "super-secret-key-999";
        var raw = $"{new string('a', 15)}{secret} trailing\u202E\n\ttext";

        // Key starts at index 15, so truncating at 20 without pre-scrubbing would leak "super".
        var scrubbed = OllamaTextSanitizer.ScrubAndSanitizeError(raw, secret, maxChars: 20);
        scrubbed.Length.ShouldBeLessThanOrEqualTo(20);
        scrubbed.ShouldNotContain("super");
        scrubbed.ShouldContain("[key]");
        scrubbed.ShouldNotContain('\u202E');

        // Sub-8-char key is intentionally left alone.
        OllamaTextSanitizer.ScrubAndSanitizeError("bad key1234", "key1234").ShouldBe("bad key1234");

        // Phase rejects HTML markup and scrubs secrets.
        OllamaTextSanitizer.SanitizePhase("<html>502 Bad Gateway</html>", secret).ShouldBe("Working");
        OllamaTextSanitizer.SanitizePhase($"pulling {secret}\u202E", secret).ShouldBe("pulling [key]");

        // Digest validation.
        OllamaTextSanitizer.SanitizeDigest("sha256:abc123").ShouldBe("sha256:abc123");
        OllamaTextSanitizer.SanitizeDigest("sha256:bad digest!").ShouldBeNull();
        OllamaTextSanitizer.SanitizeDigest(new string('a', 81)).ShouldBeNull();
    }

    [Fact]
    public async Task list_models_parses_sorts_preserves_subpath_and_sets_auth_header_only_when_present()
    {
        Uri? seenUri = null;
        string? seenAuth = null;

        using var transport = new StubTransport((req, _) =>
        {
            seenUri = req.RequestUri;
            seenAuth = req.Headers.Authorization?.ToString();
            const string json = """
                {
                  "models": [
                    {
                      "name": "qwen2.5:7b",
                      "size": 4683075440,
                      "digest": "sha256:abcdef012345",
                      "modified_at": "2026-01-15T12:00:00Z",
                      "details": {
                        "family": "qwen2\u202E",
                        "parameter_size": "7.6B",
                        "quantization_level": "Q4_K_M"
                      }
                    },
                    {
                      "model": "llama3.2:3b",
                      "size": -5,
                      "digest": "bad digest!",
                      "modified_at": "not-a-date"
                    },
                    { "size": 10 }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        });

        var client = new OllamaHttpAdminClient(transport);

        var withKey = await client.ListModelsAsync(BaseUri, "  secret-token-123  ", CancellationToken.None);
        seenUri.ShouldBe(new Uri("http://localhost:11434/ollama/api/tags"));
        seenAuth.ShouldBe("Bearer secret-token-123");
        withKey.Status.ShouldBe(OllamaCatalogStatus.Ok);
        withKey.Models.Count.ShouldBe(2);
        withKey.Models[0].Model.ShouldBe("llama3.2:3b");
        withKey.Models[0].SizeBytes.ShouldBe(0);
        withKey.Models[0].Digest.ShouldBeNull();
        withKey.Models[0].ModifiedAt.ShouldBeNull();
        withKey.Models[1].Model.ShouldBe("qwen2.5:7b");
        withKey.Models[1].SizeBytes.ShouldBe(4683075440);
        withKey.Models[1].Family.ShouldBe("qwen2");
        withKey.Models[1].ParameterSize.ShouldBe("7.6B");
        withKey.Models[1].QuantizationLevel.ShouldBe("Q4_K_M");

        await client.ListModelsAsync(BaseUri, "   ", CancellationToken.None);
        seenAuth.ShouldBeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.MethodNotAllowed, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """{"data":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"models":"nope"}""")]
    public async Task list_models_maps_non_ollama_responses(HttpStatusCode status, string body)
    {
        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

        var client = new OllamaHttpAdminClient(transport);
        var result = await client.ListModelsAsync(BaseUri, null, CancellationToken.None);

        result.Status.ShouldBe(OllamaCatalogStatus.NotOllama);
        result.Models.ShouldBeEmpty();
        result.Error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task list_models_enforces_1mib_cap_even_when_content_length_lies()
    {
        var oversized = new byte[OllamaHttpAdminClient.MaxTagsResponseBytes + 128];
        Array.Fill(oversized, (byte)' ');

        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new LyingLengthStreamContent(oversized, declaredLength: 100),
        }));

        var client = new OllamaHttpAdminClient(transport);
        var result = await client.ListModelsAsync(BaseUri, null, CancellationToken.None);
        result.Status.ShouldBe(OllamaCatalogStatus.NotOllama);
    }

    [Fact]
    public async Task list_models_maps_auth_refusal_control_char_key_timeout_and_errors()
    {
        const string secret = "my-secret-api-key";
        var sends = 0;

        using var authTransport = new StubTransport((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        });
        var authClient = new OllamaHttpAdminClient(authTransport);
        (await authClient.ListModelsAsync(BaseUri, "bad\r\nkey", CancellationToken.None)).Status.ShouldBe(OllamaCatalogStatus.Misconfigured);
        sends.ShouldBe(0);

        (await authClient.ListModelsAsync(BaseUri, secret, CancellationToken.None)).Status.ShouldBe(OllamaCatalogStatus.AuthFailed);

        using var errTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent($$"""{"error":"boom {{secret}}"}""", Encoding.UTF8, "application/json"),
        }));
        var errRes = await new OllamaHttpAdminClient(errTransport).ListModelsAsync(BaseUri, secret, CancellationToken.None);
        errRes.Status.ShouldBe(OllamaCatalogStatus.Unreachable);
        errRes.Error.ShouldNotBeNull();
        errRes.Error.ShouldNotContain(secret);
        errRes.Error.ShouldContain("[key]");

        using var refusedTransport = new StubTransport((_, _) =>
            throw new HttpRequestException("wrapped", new OllamaConnectionRefusedException("blocked metadata host")));
        var refusedRes = await new OllamaHttpAdminClient(refusedTransport).ListModelsAsync(BaseUri, null, CancellationToken.None);
        refusedRes.Status.ShouldBe(OllamaCatalogStatus.Misconfigured);
        refusedRes.Error.ShouldBe("blocked metadata host");

        using var netTransport = new StubTransport((_, _) => throw new SocketException((int)SocketError.ConnectionRefused));
        (await new OllamaHttpAdminClient(netTransport).ListModelsAsync(BaseUri, null, CancellationToken.None)).Status.ShouldBe(OllamaCatalogStatus.Unreachable);

        using var slowTransport = new StubTransport(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var timeoutClient = new OllamaHttpAdminClient(slowTransport, TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var timeoutRes = await timeoutClient.ListModelsAsync(BaseUri, null, CancellationToken.None);
        timeoutRes.Status.ShouldBe(OllamaCatalogStatus.Unreachable);
        timeoutRes.Error.ShouldBe("Ollama did not respond within 10 seconds.");
    }

    [Fact]
    public async Task pull_tracks_multi_layer_cumulative_progress_and_preserves_100_percent_during_verify()
    {
        string? seenBody = null;
        var updates = new List<OllamaPullProgressUpdate>();

        using var transport = new StubTransport(async (req, ct) =>
        {
            req.Method.ShouldBe(HttpMethod.Post);
            req.RequestUri.ShouldBe(new Uri("http://localhost:11434/ollama/api/pull"));
            seenBody = await req.Content!.ReadAsStringAsync(ct);

            var ndjson = string.Join("\r\n",
            [
                """{"status":"pulling manifest"}""",
                """{"status":"downloading sha256:aaa","digest":"sha256:aaa","completed":50,"total":100}""",
                """{"status":"downloading sha256:bbb","digest":"sha256:bbb","completed":50,"total":300}""",
                """{"status":"downloading sha256:aaa","digest":"sha256:aaa","completed":100,"total":100}""",
                """{"status":"downloading sha256:bbb","digest":"sha256:bbb","completed":300,"total":300}""",
                """{"status":"verifying sha256 digest"}""",
                """{"status":"writing manifest"}""",
                """{"status":"success"}""",
            ]);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"),
            };
        });

        var client = new OllamaHttpAdminClient(transport);
        var result = await client.PullModelAsync(
            BaseUri,
            null,
            "llama3.2:3b",
            (u, _) => { updates.Add(u); return Task.CompletedTask; },
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        using (var doc = JsonDocument.Parse(seenBody!))
        {
            doc.RootElement.GetProperty("model").GetString().ShouldBe("llama3.2:3b");
            doc.RootElement.GetProperty("stream").GetBoolean().ShouldBeTrue();
        }

        updates[0].ShouldBe(new OllamaPullProgressUpdate("pulling manifest", null, 0, 0, null));
        updates[1].Percent.ShouldBe(50);
        updates[2].CompletedBytes.ShouldBe(100);
        updates[2].TotalBytes.ShouldBe(400);
        updates[2].Percent.ShouldBe(25);
        updates[4].CompletedBytes.ShouldBe(400);
        updates[4].TotalBytes.ShouldBe(400);
        updates[4].Percent.ShouldBe(100);
        updates[5].Phase.ShouldBe("verifying sha256 digest");
        updates[5].Percent.ShouldBe(100);
        updates[5].CompletedBytes.ShouldBe(400);
        updates[5].TotalBytes.ShouldBe(400);
        updates[7].Phase.ShouldBe("success");
        updates[7].Percent.ShouldBe(100);
    }

    [Fact]
    public async Task pull_aborts_on_overlong_line_malformed_json_missing_success_and_error_frames()
    {
        var tooLongLine = new string('x', OllamaHttpAdminClient.MaxNdjsonLineBytes + 1) + "\n";
        using var longTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(tooLongLine, Encoding.UTF8, "application/x-ndjson"),
        }));
        var longRes = await new OllamaHttpAdminClient(longTransport).PullModelAsync(BaseUri, null, "m:latest", (_, _) => Task.CompletedTask, CancellationToken.None);
        longRes.Succeeded.ShouldBeFalse();
        longRes.Error.ShouldBe("Ollama returned an invalid streaming response.");

        using var badJsonTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not valid json\n", Encoding.UTF8, "application/x-ndjson"),
        }));
        var badJsonRes = await new OllamaHttpAdminClient(badJsonTransport).PullModelAsync(BaseUri, null, "m:latest", (_, _) => Task.CompletedTask, CancellationToken.None);
        badJsonRes.Succeeded.ShouldBeFalse();
        badJsonRes.Error.ShouldBe("Ollama returned an invalid streaming response.");

        using var eofTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"pulling manifest"}""" + "\n", Encoding.UTF8, "application/x-ndjson"),
        }));
        var eofRes = await new OllamaHttpAdminClient(eofTransport).PullModelAsync(BaseUri, null, "m:latest", (_, _) => Task.CompletedTask, CancellationToken.None);
        eofRes.Succeeded.ShouldBeFalse();
        eofRes.Error.ShouldBe("Connection to Ollama closed before the model pull finished.");

        using var notFoundTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":"pull model manifest: file does not exist"}""" + "\n", Encoding.UTF8, "application/x-ndjson"),
        }));
        var nfRes = await new OllamaHttpAdminClient(notFoundTransport).PullModelAsync(BaseUri, null, "nope:latest", (_, _) => Task.CompletedTask, CancellationToken.None);
        nfRes.Succeeded.ShouldBeFalse();
        nfRes.Error!.ShouldContain("was not found in the Ollama registry");

        using var diskTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":"write failed: no space left on device"}""" + "\n", Encoding.UTF8, "application/x-ndjson"),
        }));
        (await new OllamaHttpAdminClient(diskTransport).PullModelAsync(BaseUri, null, "big:latest", (_, _) => Task.CompletedTask, CancellationToken.None))
            .Error!.ShouldContain("ran out of disk space");

        using var unauthTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"error":"unauthorized: invalid token"}""" + "\n", Encoding.UTF8, "application/x-ndjson"),
        }));
        (await new OllamaHttpAdminClient(unauthTransport).PullModelAsync(BaseUri, null, "priv:latest", (_, _) => Task.CompletedTask, CancellationToken.None))
            .Error!.ShouldContain("could not authenticate");
    }

    [Fact]
    public async Task pull_throws_idle_timeout_and_propagates_user_cancellation()
    {
        using var idleTransport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new SlowStream(TimeSpan.FromSeconds(5))),
        }));
        var idleClient = new OllamaHttpAdminClient(idleTransport, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50));

        await Should.ThrowAsync<OllamaStreamIdleTimeoutException>(() =>
            idleClient.PullModelAsync(BaseUri, null, "m:latest", (_, _) => Task.CompletedTask, CancellationToken.None));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var longIdleClient = new OllamaHttpAdminClient(idleTransport, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<OperationCanceledException>(() =>
            longIdleClient.PullModelAsync(BaseUri, null, "m:latest", (_, _) => Task.CompletedTask, cts.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, OllamaDeleteOutcome.Deleted)]
    [InlineData(HttpStatusCode.NoContent, OllamaDeleteOutcome.Deleted)]
    [InlineData(HttpStatusCode.NotFound, OllamaDeleteOutcome.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, OllamaDeleteOutcome.Failed)]
    [InlineData(HttpStatusCode.Forbidden, OllamaDeleteOutcome.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, OllamaDeleteOutcome.Failed)]
    public async Task delete_model_maps_status_codes_and_sends_model_body(HttpStatusCode status, OllamaDeleteOutcome expected)
    {
        string? seenBody = null;
        using var transport = new StubTransport(async (req, ct) =>
        {
            req.Method.ShouldBe(HttpMethod.Delete);
            req.RequestUri.ShouldBe(new Uri("http://localhost:11434/ollama/api/delete"));
            seenBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":"server failure"}""", Encoding.UTF8, "application/json"),
            };
        });

        var res = await new OllamaHttpAdminClient(transport).DeleteModelAsync(BaseUri, null, "llama3.2", CancellationToken.None);
        res.Outcome.ShouldBe(expected);

        using var doc = JsonDocument.Parse(seenBody!);
        doc.RootElement.GetProperty("model").GetString().ShouldBe("llama3.2");
    }

    [Fact]
    public async Task pull_invokes_on_progress_before_stream_body_completes()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstFrameSeen = new TaskCompletionSource<OllamaPullProgressUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Encoding.UTF8.GetBytes("""{"status":"downloading sha256:aaa","digest":"sha256:aaa","completed":25,"total":100}""" + "\n");
        var final = Encoding.UTF8.GetBytes("""{"status":"success"}""" + "\n");

        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new GatedNdjsonStream(first, final, gate.Task)),
        }));

        var client = new OllamaHttpAdminClient(transport);
        var pullTask = client.PullModelAsync(
            BaseUri,
            null,
            "llama3.2:3b",
            (update, _) =>
            {
                firstFrameSeen.TrySetResult(update);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        var seen = await firstFrameSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        seen.Percent.ShouldBe(25);
        pullTask.IsCompleted.ShouldBeFalse();

        gate.SetResult();
        var result = await pullTask.WaitAsync(TimeSpan.FromSeconds(5));
        result.Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task list_models_rejects_oversized_content_length_without_reading_body_stream()
    {
        var content = new ThrowingReadContent(OllamaHttpAdminClient.MaxTagsResponseBytes + 1L);
        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = content,
        }));

        var result = await new OllamaHttpAdminClient(transport).ListModelsAsync(BaseUri, null, CancellationToken.None);

        result.Status.ShouldBe(OllamaCatalogStatus.NotOllama);
        content.ReadAttempted.ShouldBeFalse();
    }

    [Theory]
    [InlineData("bad\0key")]
    [InlineData("bad\x1bkey")]
    [InlineData("bad\tkey")]
    [InlineData("bad key")]
    [InlineData("bad\u00A0key")]
    public async Task non_crlf_control_or_whitespace_api_key_returns_misconfigured_without_sending(string badKey)
    {
        var sends = 0;
        using var transport = new StubTransport((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var client = new OllamaHttpAdminClient(transport);
        var listRes = await client.ListModelsAsync(BaseUri, badKey, CancellationToken.None);
        var pullRes = await client.PullModelAsync(BaseUri, badKey, "m:latest", (_, _) => Task.CompletedTask, CancellationToken.None);
        var delRes = await client.DeleteModelAsync(BaseUri, badKey, "m", CancellationToken.None);

        listRes.Status.ShouldBe(OllamaCatalogStatus.Misconfigured);
        pullRes.Succeeded.ShouldBeFalse();
        pullRes.Error.ShouldBe("The provider API key contains invalid header characters.");
        delRes.Outcome.ShouldBe(OllamaDeleteOutcome.Failed);
        delRes.Error.ShouldBe("The provider API key contains invalid header characters.");
        sends.ShouldBe(0);
    }

    [Fact]
    public async Task pull_caps_tracked_layers_at_256_while_still_updating_existing_layers()
    {
        var lines = new List<string>();
        lines.Add("""{"status":"downloading","digest":"sha256:000","completed":5,"total":10}""");
        for (var i = 1; i <= OllamaHttpAdminClient.MaxTrackedLayers + 20; i++)
        {
            lines.Add($$"""{"status":"downloading","digest":"sha256:{{i:D3}}","completed":10,"total":10}""");
        }
        // Update already-tracked layer 0 after cap is reached.
        lines.Add("""{"status":"downloading","digest":"sha256:000","completed":10,"total":10}""");
        lines.Add("""{"status":"success"}""");

        var payload = string.Join('\n', lines) + "\n";
        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/x-ndjson"),
        }));

        OllamaPullProgressUpdate? last = null;
        var result = await new OllamaHttpAdminClient(transport).PullModelAsync(
            BaseUri,
            null,
            "m:latest",
            (u, _) => { last = u; return Task.CompletedTask; },
            CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        last.ShouldNotBeNull();
        last!.TotalBytes.ShouldBe(OllamaHttpAdminClient.MaxTrackedLayers * 10L);
        last.CompletedBytes.ShouldBe(OllamaHttpAdminClient.MaxTrackedLayers * 10L);
        last.Percent.ShouldBe(100);
    }

    [Fact]
    public async Task list_models_sanitizes_and_caps_hostile_model_names()
    {
        var longName = new string('m', 350);
        var json = $$"""
            {
              "models": [
                { "name": "evil\u202E\u0007name\n:latest", "size": 10 },
                { "name": "\u202E\u200B", "model": "fallback\u200B:1b", "size": 10 },
                { "name": "\u202E\u200B", "size": 10 },
                { "name": "{{longName}}", "size": 10 }
              ]
            }
            """;

        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));

        var result = await new OllamaHttpAdminClient(transport).ListModelsAsync(BaseUri, null, CancellationToken.None);

        result.Status.ShouldBe(OllamaCatalogStatus.Ok);
        result.Models.Count.ShouldBe(3);
        result.Models.Select(m => m.Model).ShouldBe(
        [
            "evil name :latest",
            "fallback:1b",
            new string('m', OllamaModelName.MaxModelLength),
        ]);
    }
}
