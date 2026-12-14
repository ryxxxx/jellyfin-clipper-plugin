using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Clipper.Services;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class FileTransformationTests
{
    [Fact]
    public void InjectScriptTag_InjectsDeferredClipperScriptBeforeBodyClose()
    {
        const string html = "<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>";

        var transformed = FileTransformationCallback.InjectScriptTag(html, string.Empty, "1.0.0.0-abc123");

        Assert.Contains(
            "<script defer src=\"/Clipper/assets/clipper.js?v=1.0.0.0-abc123\"></script>",
            transformed);
        Assert.True(
            transformed.IndexOf("clipper.js", StringComparison.Ordinal) <
            transformed.IndexOf("</body>", StringComparison.Ordinal));
    }

    [Fact]
    public void InjectScriptTag_SupportsReverseProxyBaseUrlPrefix()
    {
        const string html = "<html><body></body></html>";

        var transformed = FileTransformationCallback.InjectScriptTag(html, "/jellyfin/", "1.0.0.0");

        Assert.Contains(
            "<script defer src=\"/jellyfin/Clipper/assets/clipper.js?v=1.0.0.0\"></script>",
            transformed);
    }

    [Fact]
    public void InjectScriptTag_IsIdempotent()
    {
        const string html = "<html><body></body></html>";

        var once = FileTransformationCallback.InjectScriptTag(html, string.Empty, "1.0.0.0");
        var twice = FileTransformationCallback.InjectScriptTag(once, string.Empty, "1.0.0.0");

        Assert.Equal(once, twice);
    }

    [Fact]
    public void TransformIndexHtml_HandlesFileTransformationPayload()
    {
        FileTransformationCallback.SetBaseUrlPrefix(string.Empty);
        var payload = new FileTransformationPayload { Contents = "<html><body>Hello</body></html>" };

        var output = FileTransformationCallback.TransformIndexHtml(payload);

        Assert.Contains("/Clipper/assets/clipper.js?v=", output);
    }

    [Fact]
    public void BuildPayloadArgument_HandlesJsonObjectAndString()
    {
        var json = JsonSerializer.Serialize(new { id = FileTransformationRegistrationService.TransformationId, fileNamePattern = "index\\.html$" });

        var asJsonObject = FileTransformationRegistrationService.BuildPayloadArgument(typeof(JsonObject), json);
        Assert.IsType<JsonObject>(asJsonObject);
        Assert.Equal("index\\.html$", ((JsonObject)asJsonObject!)["fileNamePattern"]?.GetValue<string>());

        var asString = FileTransformationRegistrationService.BuildPayloadArgument(typeof(string), json);
        Assert.Equal(json, asString);
    }
}
