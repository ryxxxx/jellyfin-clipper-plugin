using System.Text;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Services;

/// <summary>
/// Registers a narrowly scoped index.html fallback middleware (identical pattern to Jellyfin Enhanced)
/// so Clipper's script tag is still injected cleanly if File Transformation does not invoke our callback.
/// Non-index.html requests (video, HLS, API, WebSockets, assets) bypass this middleware with zero buffering.
/// </summary>
public sealed class ClipperIndexHtmlStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<ClipperIndexHtmlMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Strictly scoped GET index.html response middleware acting as a zero-duplicate fallback
/// when FileTransformation has not already injected Clipper's script tag.
/// </summary>
public sealed class ClipperIndexHtmlMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<ClipperIndexHtmlMiddleware> _logger;
    private int _loggedFallbackInjection;

    public ClipperIndexHtmlMiddleware(
        RequestDelegate next,
        IServerConfigurationManager serverConfig,
        ILogger<ClipperIndexHtmlMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _serverConfig = serverConfig ?? throw new ArgumentNullException(nameof(serverConfig));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || !IsIndexHtmlPath(context.Request.Path))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Request fresh, plain HTML only for this ~3 KB index.html response so stale 304/compressed responses never skip injection.
        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("If-None-Match");
        context.Request.Headers.Remove("If-Modified-Since");

        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context).ConfigureAwait(false);

            buffer.Position = 0;

            var isHtml = context.Response.StatusCode == StatusCodes.Status200OK
                && IsHtmlContentType(context.Response.ContentType)
                && !context.Response.Headers.ContainsKey("Content-Encoding");

            if (!isHtml || buffer.Length == 0 || buffer.Length > 2 * 1024 * 1024)
            {
                context.Response.Body = originalBody;
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            string html;
            using (var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true))
            {
                html = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            }

            if (FileTransformationCallback.ContainsScriptMarker(html))
            {
                // FileTransformation already injected clipper.js — pass through untouched.
                buffer.Position = 0;
                context.Response.Body = originalBody;
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            var baseUrlPrefix = ReadBaseUrlPrefix();
            var injected = FileTransformationCallback.InjectScriptTag(
                html,
                baseUrlPrefix,
                FileTransformationCallback.AssetVersion);

            if (string.Equals(injected, html, StringComparison.Ordinal))
            {
                // No </body> tag found or nothing changed — pass through untouched.
                buffer.Position = 0;
                context.Response.Body = originalBody;
                await buffer.CopyToAsync(originalBody, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            var outBytes = Encoding.UTF8.GetBytes(injected);

            context.Response.Body = originalBody;
            context.Response.Headers.Remove("ETag");
            context.Response.Headers.ContentLength = outBytes.Length;

            if (Interlocked.Exchange(ref _loggedFallbackInjection, 1) == 0)
            {
                _logger.LogInformation(
                    "Clipper injected clipper.js into index.html via request-time fallback middleware (baseUrl: '{BaseUrl}').",
                    baseUrlPrefix);
            }

            await originalBody.WriteAsync(outBytes, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    internal static bool IsIndexHtmlPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        return value.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsHtmlContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var span = contentType.AsSpan().TrimStart();
        if (!span.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return span.Length == "text/html".Length
            || span["text/html".Length] is ';' or ' ' or '\t';
    }

    private string ReadBaseUrlPrefix()
    {
        try
        {
            var raw = _serverConfig.GetNetworkConfiguration()?.BaseUrl;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return string.Empty;
            }

            var trimmed = raw.Trim().Trim('/');
            return string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
        }
        catch
        {
            return string.Empty;
        }
    }
}
