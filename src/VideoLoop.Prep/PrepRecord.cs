using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VideoLoop.Prep;

/// <summary>
/// The record of how a prepared clip was made, written next to it as "&lt;out&gt;.json" (out/loop.mkv gets
/// out/loop.mkv.json): the source's file name, size and SHA-256, every option, the values the tool chose from
/// them (frame rate, CRF, peak bitrate ...), the exact ffmpeg arguments, ffmpeg's version, Prep's own version and
/// commit, and when it was made (UTC). With the same source, options and ffmpeg build, running Prep again gives
/// the same bytes (see "bitexact" in Program), and the output's SHA-256 here shows whether it did.
///
/// Paths on this PC are cut down to file names (the source, the output, the ffmpeg and ffprobe programs),
/// because they often contain the user's name; a source given as a URL is recorded without its query string,
/// which can hold access tokens.
/// </summary>
internal static class PrepRecord
{
    /// <summary>Identifies the layout of this JSON, so a later version can change it and still be told apart.</summary>
    public const string Format = "videoloop-prep-record/1";

    /// <summary>
    /// Indented, and with "+" and quotes written as themselves rather than \u002B escapes (the default escaping is
    /// meant for JSON embedded in HTML; this file is only ever read as a file), so the ffmpeg arguments stay readable.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>What the tool chose from the options and the clip, recorded as worked out.</summary>
    /// <param name="Fps">Output frame rate.</param>
    /// <param name="FpsExpression">The same rate as given to ffmpeg's fps filter, such as "30000/1001".</param>
    /// <param name="Crf">The CRF encoded with.</param>
    /// <param name="PeakBitrate">Peak bitrate in bits/s.</param>
    /// <param name="PeakReason">Why that peak, as printed (for example "from the source").</param>
    /// <param name="Audio">"keep" or "none".</param>
    /// <param name="StartSeconds">Where in the source the loop starts.</param>
    /// <param name="LoopSeconds">Length of the finished loop.</param>
    /// <param name="LoopFrames">Frames in the finished loop.</param>
    /// <param name="FadeFrames">Frames in the cross-dissolve.</param>
    public sealed record Chosen(
        double Fps,
        string FpsExpression,
        int Crf,
        long PeakBitrate,
        string PeakReason,
        string Audio,
        double StartSeconds,
        double LoopSeconds,
        int LoopFrames,
        int FadeFrames);

    /// <summary>The path of the record for an output file: the output's path plus ".json".</summary>
    public static string PathFor(string outPath)
    {
        return outPath + ".json";
    }

    /// <summary>Builds the record and writes it next to the output. Returns its path.</summary>
    public static string Write(Opt o, Chosen chosen, IReadOnlyList<string> ffmpegArguments, string ffmpegVersion)
    {
        (long Size, string Sha256)? source = IsUrl(o.Input!) ? null : FileFacts(o.Input!);
        var output = FileFacts(o.Out);
        var record = Build(DateTimeOffset.UtcNow, o, chosen, ffmpegArguments, ffmpegVersion, source, output);
        var path = PathFor(o.Out);
        File.WriteAllText(path, record.ToJsonString(JsonOptions) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    /// <summary>
    /// The record itself, from facts already gathered, so it can be checked without ffmpeg or a real clip.
    /// <paramref name="source"/> is null when the input is a URL (its size and SHA-256 are not known here).
    /// </summary>
    public static JsonObject Build(
        DateTimeOffset createdUtc,
        Opt o,
        Chosen chosen,
        IReadOnlyList<string> ffmpegArguments,
        string ffmpegVersion,
        (long Size, string Sha256)? source,
        (long Size, string Sha256) output)
    {
        var (version, commit, informational) = PrepVersion();
        var input = o.Input ?? "";
        var sourceJson = new JsonObject();
        if (IsUrl(input))
        {
            sourceJson["url"] = WithoutQuery(input);
        }
        else
        {
            sourceJson["fileName"] = Path.GetFileName(input);
            sourceJson["sizeBytes"] = source?.Size;
            sourceJson["sha256"] = source?.Sha256;
        }

        return new JsonObject
        {
            ["format"] = Format,
            ["createdUtc"] = createdUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            ["prep"] = new JsonObject
            {
                ["version"] = version,
                ["commit"] = commit,
                ["informationalVersion"] = informational,
            },
            ["ffmpeg"] = new JsonObject
            {
                ["version"] = ffmpegVersion,
                ["arguments"] = new JsonArray(ffmpegArguments.Select(a => (JsonNode?)JsonValue.Create(RedactArgument(a, o))).ToArray()),
            },
            ["source"] = sourceJson,
            ["output"] = new JsonObject
            {
                ["fileName"] = Path.GetFileName(o.Out),
                ["sizeBytes"] = output.Size,
                ["sha256"] = output.Sha256,
            },
            ["options"] = new JsonObject
            {
                ["out"] = Path.GetFileName(o.Out),
                ["fade"] = o.FadeSeconds,
                ["length"] = o.LengthSeconds,
                ["start"] = o.StartSeconds,
                ["audio"] = o.Audio,
                ["size"] = $"{o.Width}x{o.Height}",
                ["fps"] = o.Fps,
                ["codec"] = o.Codec,
                ["crf"] = o.Crf,
                ["maxrate"] = o.MaxRateGiven ? o.MaxRate : null,
                ["preset"] = o.Preset,
                ["ffmpeg"] = Path.GetFileName(o.Ffmpeg),
                ["ffprobe"] = Path.GetFileName(o.Ffprobe),
            },
            ["chosen"] = new JsonObject
            {
                ["fps"] = chosen.Fps,
                ["fpsExpression"] = chosen.FpsExpression,
                ["crf"] = chosen.Crf,
                ["peakBitrate"] = chosen.PeakBitrate,
                ["peakReason"] = chosen.PeakReason,
                ["audio"] = chosen.Audio,
                ["startSeconds"] = chosen.StartSeconds,
                ["loopSeconds"] = chosen.LoopSeconds,
                ["loopFrames"] = chosen.LoopFrames,
                ["fadeFrames"] = chosen.FadeFrames,
            },
        };
    }

    /// <summary>The first line of "ffmpeg -version" (for example "ffmpeg version 7.1 Copyright ..."), or why there is none.</summary>
    public static string FfmpegVersion(string ffmpeg)
    {
        var output = new List<string>();
        bool ran = Program.Run(ffmpeg, ["-version"], out string error, output.Add);
        return ran && output.Count > 0 ? output[0].Trim() : $"unknown ({error.Trim()})";
    }

    /// <summary>Size and SHA-256 of a file.</summary>
    public static (long Size, string Sha256) FileFacts(string path)
    {
        using var stream = File.OpenRead(path);
        var sha = Convert.ToHexStringLower(SHA256.HashData(stream));
        return (new FileInfo(path).Length, sha);
    }

    /// <summary>
    /// Prep's version and the commit it was built from, from the informational version Directory.Build.props
    /// stamps ("0.1.0+&lt;commit&gt;"). The commit is "unknown" for a build without git.
    /// </summary>
    public static (string Version, string Commit, string Informational) PrepVersion()
    {
        var informational = typeof(PrepRecord).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var plus = informational.IndexOf('+');
        return plus < 0
            ? (informational, "unknown", informational)
            : (informational[..plus], informational[(plus + 1)..], informational);
    }

    /// <summary>The source and the output appear in the ffmpeg arguments as full paths; keep only their file names.</summary>
    private static string RedactArgument(string argument, Opt o)
    {
        if (o.Input is not null && argument == o.Input)
        {
            return IsUrl(argument) ? WithoutQuery(argument) : Path.GetFileName(argument);
        }

        return argument == o.Out ? Path.GetFileName(argument) : argument;
    }

    private static bool IsUrl(string text)
    {
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && !uri.IsFile;
    }

    private static string WithoutQuery(string url)
    {
        var uri = new Uri(url);
        return uri.GetLeftPart(UriPartial.Path);
    }
}
