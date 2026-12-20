using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class SizeOptionTests
{
    [Theory]
    [InlineData("1920x1080", 1920, 1080)]
    [InlineData("1080X1920", 1080, 1920)]
    [InlineData(" 1280x720 ", 1280, 720)]
    public void WidthAndHeightAreRead(string text, int width, int height)
    {
        Assert.Equal((width, height), Opt.ParseSize(text));
    }

    [Theory]
    [InlineData("1920")]
    [InlineData("1920x")]
    [InlineData("x1080")]
    [InlineData("1920x1080x2")]
    [InlineData("wide")]
    [InlineData("-1920x1080")]
    [InlineData("1921x1080")]
    [InlineData("0x1080")]
    public void AnythingElseIsAClearError(string text)
    {
        var error = Assert.Throws<ArgumentException>(() => Opt.ParseSize(text));

        Assert.Contains("WIDTHxHEIGHT", error.Message);
    }

    [Fact]
    public void TheCommandLineGivesTheSameClearError()
    {
        var error = Assert.Throws<ArgumentException>(() => Opt.Parse(["--input", "a.mp4", "--size", "1920"]));

        Assert.Contains("WIDTHxHEIGHT", error.Message);
    }
}

public class FaststartTests
{
    [Theory]
    [InlineData("out/loop.mp4", true)]
    [InlineData("loop.MOV", true)]
    [InlineData("loop.m4v", true)]
    [InlineData("out/loop.mkv", false)]
    [InlineData("loop.webm", false)]
    public void OnlyMp4FamilyFilesGetFaststart(string path, bool expected)
    {
        Assert.Equal(expected, Program.UsesFaststart(path));
    }
}

public class PrepRecordTests
{
    private static readonly PrepRecord.Chosen Chosen = new(30, "30/1", 18, 8_000_000, "from the source", "keep", 5, 60, 1800, 60);

    private static Opt Options(string input)
    {
        return Opt.Parse(["--input", input, "--out", Path.Combine("C:", "Users", "someone", "out", "loop.mkv"), "--size", "1280x720", "--crf", "20", "--length", "1m", "--start", "5"]);
    }

    [Fact]
    public void TheRecordHoldsTheSourceOptionsVersionsAndArguments()
    {
        var input = Path.Combine("C:", "Users", "someone", "Videos", "clip.mp4");
        var o = Options(input);
        string[] arguments = ["-i", input, "-c:v", "libx264", o.Out];

        var json = PrepRecord.Build(new DateTimeOffset(2026, 12, 20, 13, 45, 7, TimeSpan.Zero), o, Chosen, arguments,
            "ffmpeg version 7.1 Copyright (c) 2000-2024", (1234, new string('a', 64)), (99, new string('b', 64)));

        Assert.Equal(PrepRecord.Format, (string?)json["format"]);
        Assert.Equal("2026-12-20T13:45:07Z", (string?)json["createdUtc"]);
        Assert.Equal("clip.mp4", (string?)json["source"]?["fileName"]);
        Assert.Equal(1234, (long?)json["source"]?["sizeBytes"]);
        Assert.Equal(new string('a', 64), (string?)json["source"]?["sha256"]);
        Assert.Equal("loop.mkv", (string?)json["output"]?["fileName"]);
        Assert.Equal(new string('b', 64), (string?)json["output"]?["sha256"]);
        Assert.Equal("1280x720", (string?)json["options"]?["size"]);
        Assert.Equal(20, (int?)json["options"]?["crf"]);
        Assert.Equal(60, (double?)json["options"]?["length"]);
        Assert.Equal(5, (double?)json["options"]?["start"]);
        Assert.Equal(1800, (int?)json["chosen"]?["loopFrames"]);
        Assert.Equal("ffmpeg version 7.1 Copyright (c) 2000-2024", (string?)json["ffmpeg"]?["version"]);
        Assert.NotNull((string?)json["prep"]?["version"]);

        // Paths on this PC are cut down to file names, in the options and in the ffmpeg arguments alike.
        Assert.Equal(["-i", "clip.mp4", "-c:v", "libx264", "loop.mkv"], json["ffmpeg"]!["arguments"]!.AsArray().Select(a => (string?)a));
        Assert.DoesNotContain("someone", json.ToJsonString());
    }

    [Fact]
    public void AUrlSourceIsRecordedWithoutItsQueryString()
    {
        const string url = "https://example.com/videos/clip.mp4?token=secret";
        var o = Options(url);

        var json = PrepRecord.Build(DateTimeOffset.UnixEpoch, o, Chosen, ["-i", url], "ffmpeg version x", null, (1, "b"));

        Assert.Equal("https://example.com/videos/clip.mp4", (string?)json["source"]?["url"]);
        Assert.DoesNotContain("secret", json.ToJsonString());
    }

    [Fact]
    public void TheRecordGoesNextToTheOutput()
    {
        Assert.Equal(Path.Combine("out", "loop.mkv.json"), PrepRecord.PathFor(Path.Combine("out", "loop.mkv")));
    }

    [Fact]
    public void FileFactsAreSizeAndSha256()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "abc");

            // SHA-256 of "abc", from FIPS 180-2's test vectors.
            Assert.Equal((3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"), PrepRecord.FileFacts(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
