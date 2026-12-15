using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Clipper.Services;

/// <summary>
/// Payload model matching FileTransformation's PatchRequestPayload shape.
/// </summary>
public sealed class FileTransformationPayload
{
    [JsonPropertyName("contents")]
    public string? Contents { get; set; }
}

/// <summary>
/// Callback invoked by Jellyfin.Plugin.FileTransformation to inject the Clipper UI script into index.html.
/// Non-static class with a public parameterless constructor and object? parameter so it remains compatible
/// regardless of whether FileTransformation invokes statically, via Activator.CreateInstance, passes its own
/// cross-ALC PatchRequestPayload/JObject directly, or deserializes JSON into the parameter type.
/// </summary>
public class FileTransformationCallback
{
    private const string ScriptMarker = "Clipper/assets/clipper.js";

    private static volatile string _baseUrlPrefix = string.Empty;
    private static volatile ILogger? _logger;
    private static int _loggedFirstTransform;
    internal static readonly string AssetVersion = ResolveAssetVersion();

    internal static bool ContainsScriptMarker(string html)
    {
        return !string.IsNullOrEmpty(html) &&
               html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase);
    }

    internal static void Configure(string? rawBaseUrl, ILogger? logger)
    {
        SetBaseUrlPrefix(rawBaseUrl);
        _logger = logger;
    }

    internal static void SetBaseUrlPrefix(string? rawBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
        {
            _baseUrlPrefix = string.Empty;
            return;
        }

        var trimmed = rawBaseUrl.Trim().Trim('/');
        _baseUrlPrefix = string.IsNullOrEmpty(trimmed) ? string.Empty : "/" + trimmed;
    }

    /// <summary>
    /// Injects the Clipper deferred script tag into Jellyfin's index.html at serve time.
    /// Accepts any payload type (PatchRequestPayload, JObject, JsonElement, JsonNode, IDictionary, or string).
    /// </summary>
    public static string TransformIndexHtml(object? payload)
    {
        var html = ExtractContents(payload);
        if (string.IsNullOrEmpty(html))
        {
            _logger?.LogWarning(
                "Clipper FileTransformation callback received empty contents (payload type: {Type}).",
                payload?.GetType().FullName ?? "null");
            return html ?? string.Empty;
        }

        var transformed = InjectScriptTag(html, _baseUrlPrefix, AssetVersion);
        if (string.Equals(transformed, html, StringComparison.Ordinal))
        {
            return html;
        }

        TryWriteBackContents(payload, transformed);

        if (Interlocked.Exchange(ref _loggedFirstTransform, 1) == 0)
        {
            _logger?.LogInformation(
                "Clipper injected clipper.js into index.html via FileTransformation (payload type: {Type}, baseUrl: '{BaseUrl}').",
                payload?.GetType().FullName ?? "null",
                _baseUrlPrefix);
        }

        return transformed;
    }

    internal static string? ExtractContents(object? payload)
    {
        if (payload is null)
        {
            return null;
        }

        if (payload is string rawString)
        {
            // Handle JSON stringified payload like {"contents":"<html>..."} as well as raw HTML strings.
            var trimmed = rawString.TrimStart();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rawString);
                    if (TryReadJsonElementContents(doc.RootElement, out var fromJson))
                    {
                        return fromJson;
                    }
                }
                catch
                {
                    // Treat as raw HTML string below.
                }
            }

            return rawString;
        }

        if (payload is FileTransformationPayload typed)
        {
            return typed.Contents;
        }

        if (payload is JsonElement element)
        {
            return TryReadJsonElementContents(element, out var fromElement) ? fromElement : null;
        }

        if (payload is JsonNode node)
        {
            var token = node["contents"] ?? node["Contents"];
            return token?.GetValue<string>();
        }

        if (payload is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                if (entry.Key is string key &&
                    string.Equals(key, "contents", StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value?.ToString();
                }
            }
        }

        var type = payload.GetType();

        // Support Newtonsoft.Json.Linq.JObject across isolated AssemblyLoadContexts without a compile-time dependency.
        if (string.Equals(type.FullName, "Newtonsoft.Json.Linq.JObject", StringComparison.Ordinal))
        {
            var getValueMethod = type.GetMethod(
                "GetValue",
                BindingFlags.Public | BindingFlags.Instance,
                [typeof(string), typeof(StringComparison)]);

            var token = getValueMethod?.Invoke(payload, ["contents", StringComparison.OrdinalIgnoreCase]);
            if (token is not null)
            {
                return token.ToString();
            }

            var indexer = type.GetProperty("Item", [typeof(string)]);
            var byLower = indexer?.GetValue(payload, ["contents"]) ?? indexer?.GetValue(payload, ["Contents"]);
            if (byLower is not null)
            {
                return byLower.ToString();
            }
        }

        // Generic reflection fallback for cross-ALC PatchRequestPayload or custom DTOs.
        var prop = type.GetProperty("Contents", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        if (prop is not null && prop.GetIndexParameters().Length == 0)
        {
            return prop.GetValue(payload)?.ToString();
        }

        return null;
    }

    private static void TryWriteBackContents(object? payload, string transformed)
    {
        if (payload is null || payload is string || payload is JsonElement)
        {
            return;
        }

        try
        {
            if (payload is FileTransformationPayload typed)
            {
                typed.Contents = transformed;
                return;
            }

            if (payload is JsonObject jsonObject)
            {
                jsonObject["contents"] = transformed;
                return;
            }

            if (payload is IDictionary dictionary && !dictionary.IsReadOnly)
            {
                dictionary["contents"] = transformed;
                return;
            }

            var type = payload.GetType();
            if (string.Equals(type.FullName, "Newtonsoft.Json.Linq.JObject", StringComparison.Ordinal))
            {
                var jValueType = type.Assembly.GetType("Newtonsoft.Json.Linq.JValue");
                var jValueCtor = jValueType?.GetConstructor([typeof(string)]);
                var indexer = type.GetProperty("Item", [typeof(string)]);
                if (jValueCtor is not null && indexer is { CanWrite: true })
                {
                    var jVal = jValueCtor.Invoke([transformed]);
                    indexer.SetValue(payload, jVal, ["contents"]);
                    return;
                }
            }

            var prop = type.GetProperty(
                "Contents",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

            if (prop is { CanWrite: true } &&
                prop.PropertyType == typeof(string) &&
                prop.GetIndexParameters().Length == 0)
            {
                prop.SetValue(payload, transformed);
            }
        }
        catch
        {
            // Write-back is strictly best-effort; primary contract is the returned string.
        }
    }

    private static bool TryReadJsonElementContents(JsonElement element, out string? contents)
    {
        contents = null;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, "contents", StringComparison.OrdinalIgnoreCase))
            {
                contents = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()
                    : prop.Value.ToString();
                return true;
            }
        }

        return false;
    }

    internal static string InjectScriptTag(string html, string baseUrlPrefix, string version)
    {
        if (string.IsNullOrEmpty(html))
        {
            return html;
        }

        if (html.Contains(ScriptMarker, StringComparison.OrdinalIgnoreCase))
        {
            return html;
        }

        var normalizedPrefix = string.IsNullOrWhiteSpace(baseUrlPrefix)
            ? string.Empty
            : "/" + baseUrlPrefix.Trim().Trim('/');

        var scriptTag = $"<script defer src=\"{normalizedPrefix}/Clipper/assets/clipper.js?v={Uri.EscapeDataString(version)}\"></script>";

        var bodyCloseIndex = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (bodyCloseIndex >= 0)
        {
            return html.Insert(bodyCloseIndex, $"    {scriptTag}\n");
        }

        // Never append a script tag if </body> is missing (protects non-HTML / JS chunk payloads).
        return html;
    }

    private static string ResolveAssetVersion()
    {
        var assembly = typeof(Plugin).Assembly;
        var version = assembly.GetName().Version?.ToString() ?? "1.0.0.0";
        var buildStamp = assembly.ManifestModule.ModuleVersionId.ToString("N")[..8];
        return $"{version}-{buildStamp}";
    }
}

/// <summary>
/// Hooks into Jellyfin.Plugin.FileTransformation via AssemblyLoadContext.All reflection on server startup.
/// </summary>
public sealed class FileTransformationRegistrationService : IHostedService
{
    public static readonly Guid TransformationId = Guid.Parse("c4e1b892-3f71-4a0d-8e56-9a2d1f4b8c30");

    public const string IndexHtmlFileNamePattern = @"(^|[/\\])index\.html$";

    private const string FileTransformationInterfaceName = "Jellyfin.Plugin.FileTransformation.PluginInterface";

    private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IServerConfigurationManager _serverConfig;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<FileTransformationRegistrationService> _logger;
    private CancellationTokenRegistration _startedRegistration;
    private CancellationTokenSource? _retryCts;
    private volatile bool _registered;

    public FileTransformationRegistrationService(
        IServerConfigurationManager serverConfig,
        IHostApplicationLifetime applicationLifetime,
        ILogger<FileTransformationRegistrationService> logger)
    {
        _serverConfig = serverConfig ?? throw new ArgumentNullException(nameof(serverConfig));
        _applicationLifetime = applicationLifetime ?? throw new ArgumentNullException(nameof(applicationLifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var networkConfig = _serverConfig.GetNetworkConfiguration();
            FileTransformationCallback.Configure(networkConfig?.BaseUrl, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Jellyfin BaseUrl; defaulting to root path.");
            FileTransformationCallback.Configure(string.Empty, _logger);
        }

        // Register AFTER ApplicationStarted so FileTransformationStartupFilter has already initialized its middleware
        // (matching PluginPages and HomeScreenSections startup registration order).
        _startedRegistration = _applicationLifetime.ApplicationStarted.Register(() =>
        {
            if (TryRegisterTransformation())
            {
                _registered = true;
                return;
            }

            _retryCts = new CancellationTokenSource();
            _ = Task.Run(() => RetryRegistrationAsync(_retryCts.Token), CancellationToken.None);
        });

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            _startedRegistration.Dispose();
            _retryCts?.Cancel();
            _retryCts?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        if (_registered)
        {
            TryUnregisterTransformation();
            _registered = false;
        }

        return Task.CompletedTask;
    }

    private async Task RetryRegistrationAsync(CancellationToken ct)
    {
        int[] delaysMs = [2000, 4000, 8000];
        foreach (var delay in delaysMs)
        {
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (TryRegisterTransformation())
                {
                    _registered = true;
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        _logger.LogWarning(
            "Jellyfin.Plugin.FileTransformation was not found in AssemblyLoadContext.All. " +
            "Clipper API endpoints remain active, but automatic index.html script injection could not be registered. " +
            "Ensure File Transformation (IAmParadox27) is installed and enabled.");
    }

    private bool TryRegisterTransformation()
    {
        try
        {
            var pluginInterfaceType = FindPluginInterfaceType();
            if (pluginInterfaceType is null)
            {
                return false;
            }

            var registerMethod = pluginInterfaceType
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => string.Equals(m.Name, "RegisterTransformation", StringComparison.Ordinal) &&
                            m.GetParameters().Length == 1)
                .OrderByDescending(m => string.Equals(
                    m.GetParameters()[0].ParameterType.FullName,
                    "Newtonsoft.Json.Linq.JObject",
                    StringComparison.Ordinal))
                .FirstOrDefault();

            if (registerMethod is null)
            {
                _logger.LogWarning("Found FileTransformation PluginInterface, but no single-parameter RegisterTransformation method was found.");
                return false;
            }

            var targetParamType = registerMethod.GetParameters()[0].ParameterType;
            var payloadJson = JsonSerializer.Serialize(new
            {
                id = TransformationId,
                fileNamePattern = IndexHtmlFileNamePattern,
                callbackAssembly = typeof(FileTransformationCallback).Assembly.FullName,
                callbackClass = typeof(FileTransformationCallback).FullName,
                callbackMethod = nameof(FileTransformationCallback.TransformIndexHtml)
            });

            var argument = BuildPayloadArgument(targetParamType, payloadJson);
            if (argument is null)
            {
                _logger.LogWarning(
                    "Unable to construct RegisterTransformation payload for parameter type {Type}.",
                    targetParamType.FullName);
                return false;
            }

            registerMethod.Invoke(null, [argument]);
            _logger.LogInformation(
                "Registered Clipper index.html injection with Jellyfin File Transformation (paramType: {ParamType}).",
                targetParamType.FullName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register Clipper transformation with FileTransformation plugin.");
            return false;
        }
    }

    private void TryUnregisterTransformation()
    {
        try
        {
            var pluginInterfaceType = FindPluginInterfaceType();
            var removeMethod = pluginInterfaceType?
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m =>
                    string.Equals(m.Name, "RemoveTransformation", StringComparison.Ordinal) &&
                    m.GetParameters().Length == 1);

            if (removeMethod is null)
            {
                return;
            }

            var paramType = removeMethod.GetParameters()[0].ParameterType;
            object? arg = paramType == typeof(Guid)
                ? TransformationId
                : paramType == typeof(string)
                    ? TransformationId.ToString()
                    : BuildPayloadArgument(paramType, JsonSerializer.Serialize(new { id = TransformationId }));

            if (arg is not null)
            {
                removeMethod.Invoke(null, [arg]);
                _logger.LogDebug("Unregistered Clipper FileTransformation hook.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error unregistering Clipper FileTransformation hook.");
        }
    }

    internal static object? BuildPayloadArgument(Type targetParameterType, string payloadJson)
    {
        if (targetParameterType == typeof(string))
        {
            return payloadJson;
        }

        if (string.Equals(targetParameterType.FullName, "Newtonsoft.Json.Linq.JObject", StringComparison.Ordinal))
        {
            var parseMethod = targetParameterType.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
            return parseMethod?.Invoke(null, [payloadJson]);
        }

        if (targetParameterType == typeof(JsonObject))
        {
            return JsonNode.Parse(payloadJson)?.AsObject();
        }

        if (targetParameterType == typeof(JsonNode))
        {
            return JsonNode.Parse(payloadJson);
        }

        return JsonSerializer.Deserialize(payloadJson, targetParameterType, CaseInsensitiveJsonOptions);
    }

    private static Type? FindPluginInterfaceType()
    {
        var assemblies = AssemblyLoadContext.All
            .SelectMany(ctx => ctx.Assemblies)
            .Where(a => !a.IsDynamic);

        foreach (var assembly in assemblies)
        {
            var name = assembly.GetName().Name;
            if (string.Equals(name, "Jellyfin.Plugin.FileTransformation", StringComparison.OrdinalIgnoreCase) ||
                (assembly.FullName?.Contains(".FileTransformation", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                var type = assembly.GetType(FileTransformationInterfaceName);
                if (type is not null)
                {
                    return type;
                }
            }
        }

        return null;
    }
}
