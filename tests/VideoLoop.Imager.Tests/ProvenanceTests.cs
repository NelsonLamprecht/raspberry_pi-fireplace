using System.Text.Json.Nodes;
using Xunit;

namespace VideoLoop.Imager.Tests;

public class ImagerArgumentsTests
{
    [Fact]
    public void KnownOptionsAreRead()
    {
        var parsed = ImagerArguments.Parse(["--video", "clip.mkv", "--image-tag", "image-v1.2.0", "--config", "x.json", "--list"]);

        Assert.Equal("clip.mkv", parsed.Video);
        Assert.Equal("image-v1.2.0", parsed.ImageTag);
        Assert.Equal("x.json", parsed.ConfigPath);
        Assert.True(parsed.List);
        Assert.Null(parsed.OsImage);
        Assert.False(parsed.Help);
    }

    [Fact]
    public void NoArgumentsMeansNoOptions()
    {
        var parsed = ImagerArguments.Parse([]);

        Assert.Null(parsed.ConfigPath);
        Assert.False(parsed.List);
    }

    [Theory]
    [InlineData("--os-imgae", "x.img.xz")]
    [InlineData("--LIST")]
    [InlineData("stray.json")]
    [InlineData("-l")]
    public void UnknownArgumentsAreRejected(params string[] args)
    {
        var error = Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(args));
        Assert.Contains("Unknown argument", error.Message);
    }

    [Theory]
    [InlineData("--video")]
    [InlineData("--config", "--list")]
    [InlineData("--image-tag", " ")]
    public void AMissingValueIsRejected(params string[] args)
    {
        var error = Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(args));
        Assert.Contains("needs a value", error.Message);
    }

    [Fact]
    public void AnOptionGivenTwiceIsRejected()
    {
        Assert.Throws<ArgumentException>(() => ImagerArguments.Parse(["--video", "a.mkv", "--video", "b.mkv"]));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void HelpIsRecognised(string arg)
    {
        Assert.True(ImagerArguments.Parse([arg]).Help);
    }
}

// Report.Warning is static, so tests that swap it or cause warnings share one collection and never run at the
// same time (xunit runs different collections in parallel).
[Collection(nameof(Report))]
public class ImagerSettingsTests
{
    [Fact]
    public void UnknownKeysAreReportedButCommentsAndKnownKeysAreNot()
    {
        var json = """
            {
              "//": "a comment",
              "// another": "also a comment",
              "Volume": 30,
              "volume": 40,
              "Volumne": 50,
              "ImageTag": "image-v1.0.0",
            }
            """;

        Assert.Equal(["volume", "Volumne"], ImagerSettings.UnknownKeys(json));
    }

    [Fact]
    public void LoadWarnsAboutUnknownKeysAndStillLoads()
    {
        var folder = Directory.CreateTempSubdirectory("settings-").FullName;
        var path = Path.Combine(folder, "imager.json");
        File.WriteAllText(path, """{ "Volumne": 50, "Volume": 30, "ImageTag": "image-v1.0.0" }""");
        var warnings = new List<string>();
        var original = Report.Warning;
        Report.Warning = warnings.Add;
        try
        {
            var settings = ImagerSettings.Load(path);

            Assert.Equal(30, settings.Volume);
            Assert.Equal("image-v1.0.0", settings.ImageTag);
            Assert.Single(warnings);
            Assert.Contains("'Volumne'", warnings[0]);
        }
        finally
        {
            Report.Warning = original;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ASettingsFileThatIsNotAnObjectIsRefused()
    {
        Assert.Throws<InvalidDataException>(() => ImagerSettings.UnknownKeys("[1, 2]"));
    }
}

public class ImageTagTests
{
    private static string Release(string tag, bool prerelease = false, bool draft = false, params string[] assets)
    {
        var list = string.Join(",", assets.Select(a =>
            $$"""{ "name": "{{a}}", "size": 99, "browser_download_url": "https://github.com/o/r/releases/download/{{tag}}/{{a}}" }"""));
        return $$"""
            { "tag_name": "{{tag}}", "name": "", "draft": {{(draft ? "true" : "false")}}, "prerelease": {{(prerelease ? "true" : "false")}},
              "published_at": "2026-02-01T00:00:00Z", "assets": [ {{list}} ] }
            """;
    }

    [Fact]
    public void APinnedTagPicksThatReleaseWithItsManifest()
    {
        var json = Release("image-v1.0.0", assets: ["videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256", "videoloop-1.0.0.img.xz.manifest.txt"]);

        var choice = ReleaseImage.SelectTagged(json, "image-v1.0.0");

        Assert.NotNull(choice);
        Assert.Equal("image-v1.0.0", choice.Tag);
        Assert.Equal("videoloop-1.0.0.img.xz", choice.Image.Name);
        Assert.Equal("videoloop-1.0.0.img.xz.manifest.txt", choice.Manifest?.Name);
    }

    [Fact]
    public void APinnedPrereleaseIsAllowed()
    {
        var json = Release("image-v1.0.0-rc1", prerelease: true, assets: ["videoloop-1.0.0-rc1.img.xz", "videoloop-1.0.0-rc1.img.xz.sha256"]);

        var choice = ReleaseImage.SelectTagged(json, "image-v1.0.0-rc1");

        Assert.NotNull(choice);
        Assert.Null(choice.Manifest);
    }

    [Fact]
    public void APinnedReleaseWithoutAnImageGivesNull()
    {
        Assert.Null(ReleaseImage.SelectTagged(Release("image-v1.0.0", assets: ["videoloop-1.0.0.img.xz"]), "image-v1.0.0"));
    }

    [Fact]
    public void ADraftOrAnotherTagIsRefused()
    {
        var assets = new[] { "videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256" };
        Assert.Throws<InvalidOperationException>(() => ReleaseImage.SelectTagged(Release("image-v1.0.0", draft: true, assets: assets), "image-v1.0.0"));
        Assert.Throws<InvalidDataException>(() => ReleaseImage.SelectTagged(Release("image-v2.0.0", assets: assets), "image-v1.0.0"));
    }

    [Fact]
    public void TheNewestReleaseAlsoCarriesItsManifest()
    {
        var json = "[" + Release("image-v1.0.0", assets: ["videoloop-1.0.0.img.xz", "videoloop-1.0.0.img.xz.sha256", "videoloop-1.0.0.img.xz.manifest.txt"]) + "]";

        Assert.Equal("videoloop-1.0.0.img.xz.manifest.txt", ReleaseImage.SelectNewest(json)?.Manifest?.Name);
    }

    [Fact]
    public void ReleaseByTagUrlPointsAtTheTagEndpoint()
    {
        Assert.Equal(
            "https://api.github.com/repos/o/r/releases/tags/image-v1.2.0-rc1",
            ReleaseImage.ReleaseByTagUrl("o/r", "image-v1.2.0-rc1"));
    }

    [Theory]
    [InlineData("image-v1/../x")]
    [InlineData("a?b")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("with space")]
    public void ReleaseByTagUrlRefusesTagsThatWouldChangeTheUrl(string tag)
    {
        Assert.Throws<ArgumentException>(() => ReleaseImage.ReleaseByTagUrl("o/r", tag));
    }
}

public class ImageManifestTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string Other = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static string Manifest(string extra = "")
    {
        return $"""
            format: videoloop-image-manifest/1
            commit: 1111111111111111111111111111111111111111
            image-name: videoloop-1.0.0.img.xz
            image-size-uncompressed: 3221225472
            image-sha256-uncompressed: {Sha.ToUpperInvariant()}
            image-sha256-xz: {Other}
            {extra}
            [packages]
            commit: not-a-key-any-more 1.0 arm64
            """;
    }

    [Fact]
    public void KeyLinesAreReadAndThePackageListIsNot()
    {
        var manifest = ImageManifest.Parse(Manifest());

        Assert.Equal("1111111111111111111111111111111111111111", manifest.Commit);

        // 3 GiB = 3 * 1024^3 bytes.
        Assert.Equal(3221225472L, manifest.UncompressedSize);
        Assert.Equal(Sha, manifest.UncompressedSha256);
        Assert.Equal(Other, manifest.CompressedSha256);
    }

    [Fact]
    public void AManifestForAnotherImageIsRefused()
    {
        var manifest = ImageManifest.Parse(Manifest());

        manifest.CheckDescribes("videoloop-1.0.0.img.xz", Other);
        Assert.Throws<InvalidDataException>(() => manifest.CheckDescribes("videoloop-2.0.0.img.xz", Other));
        Assert.Throws<InvalidDataException>(() => manifest.CheckDescribes("videoloop-1.0.0.img.xz", Sha));
    }

    [Theory]
    [InlineData("image-size-uncompressed: -1")]
    [InlineData("image-sha256-uncompressed: abc")]
    public void MalformedValuesAreRefusedRatherThanIgnored(string line)
    {
        // The first occurrence of a key wins, so the bad line goes first.
        Assert.Throws<InvalidDataException>(() => ImageManifest.Parse(line + "\n" + Manifest()));
    }

    [Fact]
    public void TheManifestFillsInTheImageInfo()
    {
        var info = new OsImageInfo("x", "x.img.xz", 0, null, "today", "cloudinit-rpi");

        var filled = OsImage.WithManifest(info, ImageManifest.Parse(Manifest()));

        Assert.Equal(3221225472L, filled.ExtractSize);
        Assert.Equal(Sha, filled.ExtractSha256);
        Assert.Equal("1111111111111111111111111111111111111111", filled.ImageCommit);
        Assert.Same(info, OsImage.WithManifest(info, null));
    }
}

public class ProvenanceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("prov-").FullName;

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    private static readonly DateTimeOffset Written = new(2026, 12, 20, 13, 45, 7, TimeSpan.Zero);

    private static JsonObject Build(CardAnswers answers, ImagerSettings? settings = null)
    {
        settings ??= new ImagerSettings
        {
            WifiSsid = "Home",
            VideoPath = Path.Combine("C:", "Users", "someone", "Videos", "loop.mkv"),
            ImagePath = Path.Combine("C:", "Users", "someone", "Downloads", "videoloop-1.0.0.img.xz"),
            SshPublicKeyFiles = ["/home/someone/.ssh/id_ed25519.pub"],
            CacheFolder = "/home/someone/.cache/VideoLoopImager",
        };
        var image = new OsImageInfo("Video Loop image 1.0.0", "/cache/videoloop-1.0.0.img.xz", 3221225472, new string('a', 64), "2026-12-01", "cloudinit-rpi",
            "https://github.com/o/r/releases/download/image-v1.0.0/videoloop-1.0.0.img.xz", "image-v1.0.0", new string('b', 64), "1111111");
        var video = new VideoFile("/somewhere/loop.mkv", "loop.mkv", 12345, new string('c', 64));
        return Provenance.Build(Written, settings, answers, image, video, new Provenance.WriteChecks(true, true, 1048576));
    }

    [Fact]
    public void SecretsAreOnlyMarkedSetAndNeverWritten()
    {
        var psk = WifiPsk.Derive("Home", "password1");
        var hash = Sha512Crypt.Hash("hunter22");
        const string key = "ssh-ed25519 AAAAC3NzaSecretLookingKey me@laptop";
        var json = Build(new CardAnswers("living-room", hash, [key], psk));
        var text = Provenance.ToText(json);

        Assert.DoesNotContain(psk, text);
        Assert.DoesNotContain(hash, text);
        Assert.DoesNotContain("hunter22", text);
        Assert.DoesNotContain("AAAAC3NzaSecretLookingKey", text);
        Assert.DoesNotContain("me@laptop", text);

        Assert.Equal("set", (string?)json["secrets"]?["wifiPassword"]);
        Assert.Equal("set", (string?)json["secrets"]?["userPassword"]);
        Assert.Equal("set", (string?)json["secrets"]?["sshKeys"]);
        Assert.Equal(1, (int?)json["secrets"]?["sshKeyCount"]);
    }

    [Fact]
    public void MissingSecretsAreMarkedNotSet()
    {
        var json = Build(new CardAnswers("pi", null, [], null));

        Assert.Equal("not set", (string?)json["secrets"]?["wifiPassword"]);
        Assert.Equal("not set", (string?)json["secrets"]?["userPassword"]);
        Assert.Equal("not set", (string?)json["secrets"]?["sshKeys"]);
    }

    [Fact]
    public void PathsOnThisPcAreLeftOutButEveryOtherSettingIsKept()
    {
        var json = Build(new CardAnswers("pi", null, [], null));
        var text = Provenance.ToText(json);

        Assert.DoesNotContain("someone", text);
        var settings = json["settings"]!.AsObject();
        Assert.False(settings.ContainsKey("CacheFolder"));
        Assert.False(settings.ContainsKey("SshPublicKeyFiles"));
        Assert.Equal("loop.mkv", (string?)settings["VideoPath"]);
        Assert.Equal("videoloop-1.0.0.img.xz", (string?)settings["ImagePath"]);
        Assert.Equal("Home", (string?)settings["WifiSsid"]);

        // Every other setting is recorded, so one added later is not forgotten. AllowUnverifiedImage is the one
        // exception: it comes from the command line only (never imager.json) and is recorded under "checks".
        var expected = typeof(ImagerSettings).GetProperties().Select(p => p.Name).Except(["CacheFolder", "SshPublicKeyFiles", "AllowUnverifiedImage"]);
        Assert.Equal(expected.Order(), settings.Select(p => p.Key).Order());
    }

    [Fact]
    public void ImageVideoAndImagerAreRecorded()
    {
        var json = Build(new CardAnswers("living-room", null, [], null));

        Assert.Equal(Provenance.Format, (string?)json["format"]);
        Assert.Equal("2026-12-20T13:45:07Z", (string?)json["writtenUtc"]);
        Assert.Equal("living-room", (string?)json["hostname"]);
        Assert.Equal("image-v1.0.0", (string?)json["image"]?["releaseTag"]);
        Assert.Equal(new string('b', 64), (string?)json["image"]?["sha256"]);
        Assert.Equal(new string('a', 64), (string?)json["image"]?["uncompressedSha256"]);
        Assert.Equal(3221225472L, (long?)json["image"]?["uncompressedSizeBytes"]);
        Assert.Equal("1111111", (string?)json["image"]?["buildCommit"]);
        Assert.Equal("loop.mkv", (string?)json["video"]?["fileName"]);
        Assert.Equal(12345L, (long?)json["video"]?["sizeBytes"]);
        Assert.Equal(new string('c', 64), (string?)json["video"]?["sha256"]);
        Assert.False(string.IsNullOrEmpty((string?)json["imager"]?["version"]));
        Assert.False(string.IsNullOrEmpty((string?)json["imager"]?["commit"]));
    }

    [Fact]
    public void ALocalImageUrlIsKeptAsGiven()
    {
        var settings = new ImagerSettings { ImagePath = "https://example.com/x.img.xz" };
        Assert.Equal("https://example.com/x.img.xz", (string?)Provenance.RedactedSettings(settings)["ImagePath"]);
    }

    [Fact]
    public void LocalCopiesGoToOutCardsAndAreNeverOverwritten()
    {
        var first = Provenance.WriteLocalCopy(root, Written, "living-room", "{ \"n\": 1 }\n");
        var second = Provenance.WriteLocalCopy(root, Written, "living-room", "{ \"n\": 2 }\n");

        Assert.Equal(Path.Combine(root, "out", "cards", "20261220T134507Z-living-room.json"), first);
        Assert.Equal(Path.Combine(root, "out", "cards", "20261220T134507Z-living-room-2.json"), second);
        Assert.Equal("{ \"n\": 1 }\n", File.ReadAllText(first));
    }

    [Fact]
    public void TheCardCopyGoesInTheVideoloopFolderWithLinuxLineEndings()
    {
        BootPartition.WriteProvenance(root, "{\r\n}\r\n");

        Assert.Equal("{\n}\n", File.ReadAllText(Path.Combine(root, "videoloop", "provenance.json")));
    }
}
