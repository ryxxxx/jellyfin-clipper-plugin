using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Clipper.Api;
using Jellyfin.Plugin.Clipper.Configuration;
using Jellyfin.Plugin.Clipper.Models;
using Jellyfin.Plugin.Clipper.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Clipper.Tests;

public class ClipSecurityAndControllerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _fakeVideoFile;

    public ClipSecurityAndControllerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "clipper-sec-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _fakeVideoFile = Path.Combine(_tempDir, "sample.mkv");
        File.WriteAllBytes(_fakeVideoFile, [0x00, 0x01, 0x02, 0x03]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    [Fact]
    public void ControllerEndpoints_AllClipApisRequireAuthorizeAndOnlyAssetsAllowAnonymous()
    {
        var controllerType = typeof(ClipperController);
        Assert.NotNull(controllerType.GetCustomAttribute<AuthorizeAttribute>());

        var actions = controllerType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        var apiActions = new HashSet<string>
        {
            nameof(ClipperController.GetItemInfo),
            nameof(ClipperController.CreateClip),
            nameof(ClipperController.GetClipStatus),
            nameof(ClipperController.DownloadClip),
            nameof(ClipperController.DeleteClip)
        };

        var assetActions = new HashSet<string>
        {
            nameof(ClipperController.GetScript),
            nameof(ClipperController.GetStyles)
        };

        foreach (var method in actions)
        {
            if (apiActions.Contains(method.Name))
            {
                Assert.NotNull(method.GetCustomAttribute<AuthorizeAttribute>());
                Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
            }
            else if (assetActions.Contains(method.Name))
            {
                Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
            }
        }
    }

    [Fact]
    public void UserAuthorizationService_RejectsUnauthenticatedAndApiKeyWithoutUser()
    {
        var userManager = new Mock<IUserManager>();
        var libraryManager = new Mock<ILibraryManager>();
        var mediaSourceManager = new Mock<IMediaSourceManager>();
        var service = new UserAuthorizationService(userManager.Object, libraryManager.Object, mediaSourceManager.Object);

        Assert.Null(service.ResolveAuthenticatedUser(null));
        Assert.Null(service.ResolveAuthenticatedUser(new ClaimsPrincipal(new ClaimsIdentity())));

        var apiKeyPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(UserAuthorizationService.JellyfinIsApiKeyClaimType, "true")],
            authenticationType: "CustomAuthentication"));

        Assert.Null(service.ResolveAuthenticatedUser(apiKeyPrincipal));
    }

    [Fact]
    public void UserAuthorizationService_ResolvesUserFromJellyfinUserIdClaim()
    {
        var user = CreateUser("alice");
        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var service = new UserAuthorizationService(
            userManager.Object,
            Mock.Of<ILibraryManager>(),
            Mock.Of<IMediaSourceManager>());

        var principal = CreatePrincipal(user);
        var resolved = service.ResolveAuthenticatedUser(principal);

        Assert.Same(user, resolved);
    }

    [Fact]
    public void UserAuthorizationService_DeniesInvisibleItemWith403()
    {
        var user = CreateUser("bob");
        var itemId = Guid.NewGuid();
        var hiddenVideo = new Mock<Video>();
        hiddenVideo.Setup(v => v.IsVisible(user, false)).Returns(false);
        hiddenVideo.Setup(v => v.IsVisibleStandalone(user)).Returns(false);

        var userManager = new Mock<IUserManager>();
        userManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var libraryManager = new Mock<ILibraryManager>();
        libraryManager.Setup(m => m.GetItemById(itemId)).Returns(hiddenVideo.Object);

        var service = new UserAuthorizationService(
            userManager.Object,
            libraryManager.Object,
            Mock.Of<IMediaSourceManager>());

        var result = service.ResolveAuthorizedVideo(CreatePrincipal(user), itemId, out var statusCode, out _);

        Assert.Null(result);
        Assert.Equal(403, statusCode);
    }

    [Fact]
    public void Controller_EnforcesOwnershipOnStatusDownloadAndDelete()
    {
        var alice = CreateUser("alice");
        var bob = CreateUser("bob");
        var store = CreateStore();

        Assert.True(store.TryRegisterJob(alice.Id, Guid.NewGuid(), ClipFormat.Mp4, "Movie_00-01-00.mp4", out var aliceJob, out _));
        Assert.NotNull(aliceJob);
        File.WriteAllBytes(aliceJob!.FilePath, [1, 2, 3, 4, 5]);
        aliceJob.MarkCompleted(5, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(30));

        var authMock = new Mock<IUserAuthorizationService>();
        authMock.Setup(a => a.ResolveAuthenticatedUser(It.IsAny<ClaimsPrincipal>()))
            .Returns((ClaimsPrincipal p) => p.FindFirst(UserAuthorizationService.JellyfinUserIdClaimType)?.Value == alice.Id.ToString("N") ? alice : bob);

        var controller = CreateController(authMock.Object, store, Mock.Of<IClipRenderService>(), bob);

        // Bob tries to poll status -> 403
        var statusResult = controller.GetClipStatus(aliceJob.ClipId).Result as ObjectResult;
        Assert.NotNull(statusResult);
        Assert.Equal(StatusCodes.Status403Forbidden, statusResult!.StatusCode);

        // Bob tries to download -> 403
        var downloadResult = controller.DownloadClip(aliceJob.ClipId) as ObjectResult;
        Assert.NotNull(downloadResult);
        Assert.Equal(StatusCodes.Status403Forbidden, downloadResult!.StatusCode);

        // Bob tries to delete -> 403
        var deleteResult = controller.DeleteClip(aliceJob.ClipId) as ObjectResult;
        Assert.NotNull(deleteResult);
        Assert.Equal(StatusCodes.Status403Forbidden, deleteResult!.StatusCode);

        // Alice's clip must still exist and be accessible to Alice
        SetControllerUser(controller, alice);
        var aliceStatus = controller.GetClipStatus(aliceJob.ClipId).Result as OkObjectResult;
        Assert.NotNull(aliceStatus);
        Assert.Equal(StatusCodes.Status200OK, aliceStatus!.StatusCode);

        var aliceDownload = controller.DownloadClip(aliceJob.ClipId) as PhysicalFileResult;
        Assert.NotNull(aliceDownload);
        Assert.Equal("Movie_00-01-00.mp4", aliceDownload!.FileDownloadName);

        var aliceDelete = controller.DeleteClip(aliceJob.ClipId) as NoContentResult;
        Assert.NotNull(aliceDelete);
        Assert.False(File.Exists(aliceJob.FilePath));
    }

    [Fact]
    public void CreateClip_EnforcesDurationCapsGifQualityCapAndPerUserConcurrency()
    {
        var alice = CreateUser("alice");
        var videoId = Guid.NewGuid();
        var videoMock = new Mock<Video>();
        videoMock.Object.Id = videoId;
        videoMock.Object.Name = "Test Movie";
        videoMock.Object.RunTimeTicks = TimeSpan.FromMinutes(10).Ticks;

        var mediaSource = new MediaSourceInfo
        {
            Id = "ms-1",
            Protocol = MediaProtocol.File,
            Path = _fakeVideoFile,
            RunTimeTicks = TimeSpan.FromMinutes(10).Ticks,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Width = 1920, Height = 1080 },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", IsDefault = true }
            ]
        };

        var authorized = new AuthorizedMediaResult(alice, videoMock.Object, [mediaSource]);
        var authMock = new Mock<IUserAuthorizationService>();
        int okCode = 200;
        string? noErr = null;
        authMock.Setup(a => a.ResolveAuthorizedVideo(It.IsAny<ClaimsPrincipal>(), videoId, out okCode, out noErr))
            .Returns(authorized);
        string? msErr = null;
        authMock.Setup(a => a.ResolveMediaSource(authorized, It.IsAny<string?>(), out msErr))
            .Returns(mediaSource);
        bool hasAudio = true;
        string? audioErr = null;
        authMock.Setup(a => a.ResolveAudioStreamIndex(mediaSource, It.IsAny<int?>(), out hasAudio, out audioErr))
            .Returns(1);
        string? subErr = null;
        authMock.Setup(a => a.ResolveSubtitleTrack(mediaSource, It.IsAny<int?>(), out subErr))
            .Returns((ResolvedSubtitleTrack?)null);

        var store = CreateStore();
        var renderMock = new Mock<IClipRenderService>();
        var controller = CreateController(authMock.Object, store, renderMock.Object, alice);

        // 1. GIF at 1080p must be rejected (400)
        var gif1080 = controller.CreateClip(new CreateClipRequest
        {
            ItemId = videoId,
            StartSeconds = 10,
            EndSeconds = 20,
            Format = "gif",
            Quality = 1080
        }).Result as BadRequestObjectResult;
        Assert.NotNull(gif1080);

        // 2. GIF > 15s must be rejected (400)
        var gifTooLong = controller.CreateClip(new CreateClipRequest
        {
            ItemId = videoId,
            StartSeconds = 10,
            EndSeconds = 26,
            Format = "gif",
            Quality = 720
        }).Result as BadRequestObjectResult;
        Assert.NotNull(gifTooLong);

        // 3. MP4 > 60s must be rejected (400)
        var mp4TooLong = controller.CreateClip(new CreateClipRequest
        {
            ItemId = videoId,
            StartSeconds = 10,
            EndSeconds = 71,
            Format = "mp4",
            Quality = 1080
        }).Result as BadRequestObjectResult;
        Assert.NotNull(mp4TooLong);

        // 4. Valid MP4 succeeds (202 Accepted)
        var validFirst = controller.CreateClip(new CreateClipRequest
        {
            ItemId = videoId,
            StartSeconds = 10,
            EndSeconds = 25,
            Format = "mp4",
            Quality = 720
        }).Result as AcceptedResult;
        Assert.NotNull(validFirst);
        renderMock.Verify(r => r.EnqueueRender(It.IsAny<ClipJobRecord>(), It.IsAny<ClipRenderRequest>()), Times.Once);

        // 5. Second concurrent render for the same user is rejected with 429 Too Many Requests
        var secondConcurrent = controller.CreateClip(new CreateClipRequest
        {
            ItemId = videoId,
            StartSeconds = 30,
            EndSeconds = 40,
            Format = "mp4",
            Quality = 480
        }).Result as ObjectResult;
        Assert.NotNull(secondConcurrent);
        Assert.Equal(StatusCodes.Status429TooManyRequests, secondConcurrent!.StatusCode);
    }

    [Fact]
    public void UserAuthorizationService_RejectsNonLocalMediaSourcesAndInvalidStreamIndices()
    {
        var user = CreateUser("carol");
        var video = new Mock<Video>().Object;
        var remoteSource = new MediaSourceInfo
        {
            Id = "remote-1",
            Protocol = MediaProtocol.Http,
            Path = "https://example.com/video.mp4"
        };
        var localSource = new MediaSourceInfo
        {
            Id = "local-1",
            Protocol = MediaProtocol.File,
            Path = _fakeVideoFile,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip" }
            ]
        };

        var authorized = new AuthorizedMediaResult(user, video, [remoteSource, localSource]);
        var service = new UserAuthorizationService(
            Mock.Of<IUserManager>(),
            Mock.Of<ILibraryManager>(),
            Mock.Of<IMediaSourceManager>());

        // Non-local HTTP source rejected
        Assert.Null(service.ResolveMediaSource(authorized, "remote-1", out _));
        // Unknown mediaSourceId rejected
        Assert.Null(service.ResolveMediaSource(authorized, "does-not-exist", out _));
        // Local source resolves
        Assert.Same(localSource, service.ResolveMediaSource(authorized, "local-1", out _));

        // Unknown audio/subtitle indices rejected
        service.ResolveAudioStreamIndex(localSource, 99, out _, out var audioErr);
        Assert.NotNull(audioErr);
        Assert.Null(service.ResolveSubtitleTrack(localSource, 99, out var subErr));
        Assert.NotNull(subErr);

        // Valid embedded text subtitle resolves
        var validSub = service.ResolveSubtitleTrack(localSource, 2, out var okSubErr);
        Assert.Null(okSubErr);
        Assert.NotNull(validSub);
        Assert.Equal(SubtitleKind.TextEmbedded, validSub!.Kind);
    }

    [Fact]
    public void Controller_ServesEmbeddedJsCssAndConfigResources()
    {
        var assembly = typeof(Plugin).Assembly;
        Assert.NotNull(assembly.GetManifestResourceStream("Jellyfin.Plugin.Clipper.Configuration.configPage.html"));
        Assert.NotNull(assembly.GetManifestResourceStream("Jellyfin.Plugin.Clipper.Web.clipper.js"));
        Assert.NotNull(assembly.GetManifestResourceStream("Jellyfin.Plugin.Clipper.Web.clipper.css"));

        var controller = CreateController(
            Mock.Of<IUserAuthorizationService>(),
            CreateStore(),
            Mock.Of<IClipRenderService>(),
            CreateUser("viewer"));

        var jsResult = controller.GetScript("1.0.0.0") as FileStreamResult;
        Assert.NotNull(jsResult);
        Assert.Equal("application/javascript; charset=utf-8", jsResult!.ContentType);
        jsResult.FileStream.Dispose();

        var cssResult = controller.GetStyles("1.0.0.0") as FileStreamResult;
        Assert.NotNull(cssResult);
        Assert.Equal("text/css; charset=utf-8", cssResult!.ContentType);
        cssResult.FileStream.Dispose();

        // Verify both GET and HEAD are supported on static asset endpoints
        var getScriptMethod = typeof(ClipperController).GetMethod(nameof(ClipperController.GetScript))!;
        Assert.NotNull(getScriptMethod.GetCustomAttribute<HttpGetAttribute>());
        var scriptHead = getScriptMethod.GetCustomAttribute<HttpHeadAttribute>();
        Assert.NotNull(scriptHead);
        Assert.Equal("assets/clipper.js", scriptHead!.Template);

        var getStylesMethod = typeof(ClipperController).GetMethod(nameof(ClipperController.GetStyles))!;
        Assert.NotNull(getStylesMethod.GetCustomAttribute<HttpGetAttribute>());
        var stylesHead = getStylesMethod.GetCustomAttribute<HttpHeadAttribute>();
        Assert.NotNull(stylesHead);
        Assert.Equal("assets/clipper.css", stylesHead!.Template);
    }

    [Fact]
    public void ApiDtos_SerializeAndDeserializeAsCamelCaseUnderJellyfinPascalCaseJsonDefaults()
    {
        // Jellyfin's global System.Text.Json options use PropertyNamingPolicy = null (PascalCase).
        var jellyfinJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = null,
            PropertyNameCaseInsensitive = false
        };

        var itemId = Guid.NewGuid();
        var info = new ClipItemInfoResponse
        {
            ItemId = itemId,
            Title = "Example Movie",
            DurationSeconds = 120.5,
            DefaultMediaSourceId = "ms-1",
            MediaSources =
            [
                new ClipMediaSourceDto
                {
                    Id = "ms-1",
                    Name = "1080p",
                    DurationSeconds = 120.5,
                    IsLocalFile = true,
                    AudioStreams = [new ClipAudioStreamDto { Index = 1, DisplayTitle = "English AAC", IsDefault = true }],
                    SubtitleStreams = [new ClipSubtitleStreamDto { Index = 2, DisplayTitle = "English SRT", IsTextSubtitle = true, CanBurnIn = true }]
                }
            ],
            Limits = new ClipServerLimitsDto
            {
                MaxMp4DurationSeconds = 60,
                MaxGifDurationSeconds = 15,
                MinDurationSeconds = 0.5,
                EnableAutoCrop = true
            }
        };

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(info, jellyfinJsonOptions)))
        {
            var root = doc.RootElement;
            Assert.Equal(itemId, root.GetProperty("itemId").GetGuid());
            Assert.Equal("ms-1", root.GetProperty("defaultMediaSourceId").GetString());
            var ms = root.GetProperty("mediaSources")[0];
            Assert.True(ms.GetProperty("isLocalFile").GetBoolean());
            Assert.Equal("English AAC", ms.GetProperty("audioStreams")[0].GetProperty("displayTitle").GetString());
            Assert.True(ms.GetProperty("subtitleStreams")[0].GetProperty("canBurnIn").GetBoolean());
            Assert.Equal(60, root.GetProperty("limits").GetProperty("maxMp4DurationSeconds").GetInt32());
        }

        var status = new ClipStatusResponse
        {
            ClipId = Guid.NewGuid(),
            Status = ClipJobStatus.Completed,
            Stage = "Ready",
            Progress = 100,
            Format = "mp4",
            DownloadFileName = "Example_00-00-10.mp4",
            FileSizeBytes = 123456
        };

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(status, jellyfinJsonOptions)))
        {
            var root = doc.RootElement;
            Assert.Equal(status.ClipId, root.GetProperty("clipId").GetGuid());
            Assert.Equal("Completed", root.GetProperty("status").GetString());
            Assert.Equal("Ready", root.GetProperty("stage").GetString());
            Assert.Equal(100, root.GetProperty("progress").GetInt32());
            Assert.Equal("Example_00-00-10.mp4", root.GetProperty("downloadFileName").GetString());
            Assert.Equal(123456, root.GetProperty("fileSizeBytes").GetInt64());
        }

        var reqJson = $$"""
        {
            "itemId": "{{itemId}}",
            "mediaSourceId": "ms-1",
            "startSeconds": 10.5,
            "endSeconds": 25.0,
            "format": "mp4",
            "quality": 720,
            "audioStreamIndex": 1,
            "subtitleStreamIndex": 2,
            "cropBlackBars": true
        }
        """;

        var deserialized = JsonSerializer.Deserialize<CreateClipRequest>(reqJson, jellyfinJsonOptions);
        Assert.NotNull(deserialized);
        Assert.Equal(itemId, deserialized!.ItemId);
        Assert.Equal("ms-1", deserialized.MediaSourceId);
        Assert.Equal(10.5, deserialized.StartSeconds);
        Assert.Equal(25.0, deserialized.EndSeconds);
        Assert.Equal("mp4", deserialized.Format);
        Assert.Equal(720, deserialized.Quality);
        Assert.Equal(1, deserialized.AudioStreamIndex);
        Assert.Equal(2, deserialized.SubtitleStreamIndex);
        Assert.True(deserialized.CropBlackBars);
    }

    private ClipStore CreateStore()
    {
        return new ClipStore(
            Path.Combine(_tempDir, "cache"),
            () => new PluginConfiguration(),
            TimeProvider.System,
            NullLogger<ClipStore>.Instance);
    }

    private static ClipperController CreateController(
        IUserAuthorizationService authService,
        IClipStore store,
        IClipRenderService renderService,
        User user)
    {
        var controller = new ClipperController(
            authService,
            store,
            renderService,
            () => new PluginConfiguration(),
            NullLogger<ClipperController>.Instance);

        SetControllerUser(controller, user);
        return controller;
    }

    private static void SetControllerUser(ClipperController controller, User user)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = CreatePrincipal(user)
            }
        };
    }

    private static User CreateUser(string username)
    {
        return new User(username, "default", "default");
    }

    private static ClaimsPrincipal CreatePrincipal(User user)
    {
        var claims = new[]
        {
            new Claim(UserAuthorizationService.JellyfinUserIdClaimType, user.Id.ToString("N")),
            new Claim(ClaimTypes.Name, user.Username)
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "CustomAuthentication"));
    }
}
