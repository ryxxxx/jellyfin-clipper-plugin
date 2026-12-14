using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Clipper.Services;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class FileTransformationTests
{
    private sealed class ForeignPatchRequestPayload
    {
        public string? Contents { get; set; }
    }

    [Fact]
    public void InjectScriptTag_InjectsDeferredClipperScriptBeforeBodyClose()
    {
        const string html = "<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>";

        var transformed = FileTransformationCallback.InjectScriptTag(html, string.Empty, "1.0.1.0-abc123");

        Assert.Contains(
            "<script defer src=\"/Clipper/assets/clipper.js?v=1.0.1.0-abc123\"></script>",
            transformed);
        Assert.True(
            transformed.IndexOf("clipper.js", StringComparison.Ordinal) <
            transformed.IndexOf("</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void InjectScriptTag_SupportsReverseProxyBaseUrlPrefix()
    {
        const string html = "<html><body></body></html>";

        var transformed = FileTransformationCallback.InjectScriptTag(html, "/jellyfin/", "1.0.1.0");

        Assert.Contains(
            "<script defer src=\"/jellyfin/Clipper/assets/clipper.js?v=1.0.1.0\"></script>",
            transformed);
    }

    [Fact]
    public void InjectScriptTag_IsIdempotent()
    {
        const string html = "<html><body></body></html>";

        var once = FileTransformationCallback.InjectScriptTag(html, string.Empty, "1.0.1.0");
        var twice = FileTransformationCallback.InjectScriptTag(once, string.Empty, "1.0.1.0");

        Assert.Equal(once, twice);
    }

    [Fact]
    public void TransformIndexHtml_HandlesTypedForeignJsonDictionaryAndStringPayloads()
    {
        FileTransformationCallback.SetBaseUrlPrefix(string.Empty);

        // 1. Activator.CreateInstance must succeed (non-static class)
        Assert.NotNull(Activator.CreateInstance(typeof(FileTransformationCallback)));

        // 2. Typed FileTransformationPayload
        var typed = new FileTransformationPayload { Contents = "<html><body>Hello</body></html>" };
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml(typed));

        // 3. Cross-ALC foreign PatchRequestPayload passed directly (also writes back Contents)
        var foreign = new ForeignPatchRequestPayload { Contents = "<html><body>Foreign</body></html>" };
        var foreignOut = FileTransformationCallback.TransformIndexHtml(foreign);
        Assert.Contains("/Clipper/assets/clipper.js?v=", foreignOut);
        Assert.Equal(foreignOut, foreign.Contents);

        // 4. System.Text.Json JsonElement (produced when deserializing JSON into typeof(object))
        var jsonElement = JsonSerializer.Deserialize<object>("{\"contents\":\"<html><body>Elem</body></html>\"}");
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml(jsonElement));

        // 5. System.Text.Json JsonObject
        var jsonObj = JsonNode.Parse("{\"contents\":\"<html><body>Node</body></html>\"}");
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml(jsonObj));

        // 6. Dictionary payload
        var dict = new Dictionary<string, object?> { ["contents"] = "<html><body>Dict</body></html>" };
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml(dict));

        // 7. Raw HTML string and JSON string
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml("<html><body>Raw</body></html>"));
        Assert.Contains("/Clipper/assets/clipper.js?v=", FileTransformationCallback.TransformIndexHtml("{\"contents\":\"<html><body>JsonStr</body></html>\"}"));
    }

    [Fact]
    public void BuildPayloadArgument_HandlesJsonObjectStringAndCaseInsensitiveDto()
    {
        var json = JsonSerializer.Serialize(new { id = FileTransformationRegistrationService.TransformationId, fileNamePattern = "index\\.html$" });

        var asJsonObject = FileTransformationRegistrationService.BuildPayloadArgument(typeof(JsonObject), json);
        Assert.IsType<JsonObject>(asJsonObject);
        Assert.Equal("index\\.html$", ((JsonObject)asJsonObject!)["fileNamePattern"]?.GetValue<string>());

        var asString = FileTransformationRegistrationService.BuildPayloadArgument(typeof(string), json);
        Assert.Equal(json, asString);
    }

    [Fact]
    public async Task FallbackMiddleware_InjectsIntoIndexHtmlWhenNotAlreadyInjected()
    {
        var serverConfig = new Mock<IServerConfigurationManager>();
        var middleware = new ClipperIndexHtmlMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.WriteAsync("<!DOCTYPE html><html><body><div id=\"root\"></div></body></html>");
            },
            serverConfig.Object,
            NullLogger<ClipperIndexHtmlMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/web/index.html";
        context.Request.Headers["Accept-Encoding"] = "gzip, br";
        var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context);

        responseStream.Position = 0;
        var html = await new StreamReader(responseStream, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("/Clipper/assets/clipper.js?v=", html);
        Assert.Equal(responseStream.Length, context.Response.ContentLength);
    }

    [Fact]
    public async Task FallbackMiddleware_DoesNotDoubleInjectWhenFileTransformationAlreadyInjected()
    {
        var original = "<html><body><script defer src=\"/Clipper/assets/clipper.js?v=ft\"></script></body></html>";
        var middleware = new ClipperIndexHtmlMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "text/html";
                await ctx.Response.WriteAsync(original);
            },
            Mock.Of<IServerConfigurationManager>(),
            NullLogger<ClipperIndexHtmlMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/web/index.html";
        var responseStream = new MemoryStream();
        context.Response.Body = responseStream;

        await middleware.InvokeAsync(context);

        responseStream.Position = 0;
        var html = await new StreamReader(responseStream, Encoding.UTF8).ReadToEndAsync();
        Assert.Equal(original, html);
    }

    [Fact]
    public async Task FallbackMiddleware_BypassesVideoHlsAndApiRequestsCompletely()
    {
        Stream? seenBodyDuringNext = null;
        var middleware = new ClipperIndexHtmlMiddleware(
            ctx =>
            {
                seenBodyDuringNext = ctx.Response.Body;
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            Mock.Of<IServerConfigurationManager>(),
            NullLogger<ClipperIndexHtmlMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/Videos/1234/hls1/main/0.mp4";
        var originalBody = new MemoryStream();
        context.Response.Body = originalBody;

        await middleware.InvokeAsync(context);

        // Must pass original stream straight through without any MemoryStream buffering.
        Assert.Same(originalBody, seenBodyDuringNext);
    }
}
