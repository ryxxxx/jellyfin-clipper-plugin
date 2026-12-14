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
/// Payload deserialized by Jellyfin.Plugin.FileTransformation when invoking TransformIndexHtml.
/// Compatible with both Newtonsoft.Json (case-insensitive property match) and System.Text.Json ([JsonPropertyName]).
/// </summary>
public sealed class FileTransformationPayload
{
    [JsonPropertyName("contents")]
    public string? Contents { get; set; }
}

/// <summary>
/// Static callback invoked by Jellyfin.Plugin.FileTransformation to inject the Clipper UI script into index.html.
/// </summary>
public static class FileTransformationCallback
{
    private const string ScriptMarker = "Clipper/assets/clipper.js";

    private static volatile string _baseUrlPrefix = string.Empty;
    private static readonly string AssetVersion = ResolveAssetVersion();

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
    /// </summary>
    public static string TransformIndexHtml(FileTransformationPayload? payload)
    {
        var html = payload?.Contents;
        if (string.IsNullOrEmpty(html))
        {
            return html ?? string.Empty;
        }

        return InjectScriptTag(html, _baseUrlPrefix, AssetVersion);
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

        var headCloseIndex = html.LastIndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headCloseIndex >= 0)
        {
            return html.Insert(headCloseIndex, $"    {scriptTag}\n");
        }

        return html + "\n" + scriptTag;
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

    private const string FileTransformationInterfaceName = "Jellyfin.Plugin.FileTransformation.PluginInterface";

    private readonly IServerConfigurationManager _serverConfig;
    private readonly ILogger<FileTransformationRegistrationService> _logger;
    private CancellationTokenSource? _retryCts;
    private volatile bool _registered;

    public FileTransformationRegistrationService(
        IServerConfigurationManager serverConfig,
        ILogger<FileTransformationRegistrationService> logger)
    {
        _serverConfig = serverConfig ?? throw new ArgumentNullException(nameof(serverConfig));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var networkConfig = _serverConfig.GetNetworkConfiguration();
            FileTransformationCallback.SetBaseUrlPrefix(networkConfig?.BaseUrl);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Jellyfin BaseUrl; defaulting to root path.");
            FileTransformationCallback.SetBaseUrlPrefix(string.Empty);
        }

        if (TryRegisterTransformation())
        {
            _registered = true;
            return Task.CompletedTask;
        }

        // Retry briefly in background in case FileTransformation initializes slightly later in startup.
        _retryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(() => RetryRegistrationAsync(_retryCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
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

            var registerMethod = pluginInterfaceType.GetMethod(
                "RegisterTransformation",
                BindingFlags.Public | BindingFlags.Static);

            if (registerMethod is null)
            {
                _logger.LogWarning("Found FileTransformation PluginInterface, but RegisterTransformation method was missing.");
                return false;
            }

            var parameters = registerMethod.GetParameters();
            if (parameters.Length != 1)
            {
                _logger.LogWarning(
                    "Unexpected RegisterTransformation signature with {Count} parameter(s).",
                    parameters.Length);
                return false;
            }

            var payloadJson = JsonSerializer.Serialize(new
            {
                id = TransformationId,
                fileNamePattern = "index\\.html$",
                callbackAssembly = typeof(FileTransformationCallback).Assembly.FullName,
                callbackClass = typeof(FileTransformationCallback).FullName,
                callbackMethod = nameof(FileTransformationCallback.TransformIndexHtml)
            });

            var argument = BuildPayloadArgument(parameters[0].ParameterType, payloadJson);
            if (argument is null)
            {
                _logger.LogWarning(
                    "Unable to construct RegisterTransformation payload for parameter type {Type}.",
                    parameters[0].ParameterType.FullName);
                return false;
            }

            registerMethod.Invoke(null, [argument]);
            _logger.LogInformation("Registered Clipper index.html injection with Jellyfin File Transformation.");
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
            var removeMethod = pluginInterfaceType?.GetMethod(
                "RemoveTransformation",
                BindingFlags.Public | BindingFlags.Static);

            if (removeMethod is null)
            {
                return;
            }

            var parameters = removeMethod.GetParameters();
            if (parameters.Length != 1)
            {
                return;
            }

            var paramType = parameters[0].ParameterType;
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

        return JsonSerializer.Deserialize(payloadJson, targetParameterType);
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
