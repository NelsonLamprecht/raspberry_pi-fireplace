using System.IO.Compression;
using System.Security.Cryptography;

namespace VideoLoop.Imager;

/// <summary>One binary package from a repository's Packages index.</summary>
public sealed record DebPackage(
    string Name,
    string Version,
    string Repository,
    string Filename,
    long Size,
    string Sha256,
    string Priority,
    bool Essential,
    string Depends,
    string PreDepends,
    string Provides,
    string Source)
{
    public string Url => Repository.TrimEnd('/') + "/" + Filename;

    /// <summary>
    /// Packages every Debian-based system normally has: Essential ones and the "required" and "important"
    /// priorities. Only used as a guess when the image's real package list is not available; it is wrong
    /// when the repositories have moved on and mpv needs a newer version of one of them.
    /// </summary>
    public bool InBaseSystem => Essential || Priority is "required" or "important";
}

/// <summary>
/// Gets mpv (and anything else the player needs) onto the card as .deb files, so the first boot installs
/// it without any network. Windows has no apt, so this does apt's job in miniature: read the repositories'
/// package lists, work out every package mpv needs that is not already in the OS, download those files and
/// check each one's SHA-256 against the list.
/// </summary>
public static class OfflinePackages
{
    /// <summary>What the player needs on top of Raspberry Pi OS Lite: the player, and the ALSA tools used to test sound.</summary>
    public static readonly string[] Roots = ["mpv", "alsa-utils"];

    /// <summary>
    /// The repositories a Trixie Pi uses, with the "suite" (release name) and component. Raspberry Pi's
    /// own repository comes first; it carries Pi builds of ffmpeg and mpv with hardware video decoding,
    /// and they have higher version numbers, so they win just as they would with apt.
    /// </summary>
    private static readonly (string BaseUrl, string Suite)[] Repositories =
    [
        ("https://archive.raspberrypi.com/debian", "trixie"),
        ("https://deb.debian.org/debian", "trixie"),
        ("https://deb.debian.org/debian", "trixie-updates"),
        ("https://deb.debian.org/debian-security", "trixie-security"),
    ];

    private const string Component = "main";

    private const string Architecture = "arm64";

    /// <summary>Downloads the needed .deb files into <paramref name="targetFolder"/> and returns their total size.</summary>
    /// <param name="installed">
    /// The packages on the image (name -> version), or null when unknown; see <see cref="PackageIndex.Resolve"/>.
    /// </param>
    public static async Task<long> FetchAsync(
        string cacheFolder,
        string targetFolder,
        IReadOnlyDictionary<string, string>? installed,
        CancellationToken cancel)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        var index = new PackageIndex();
        foreach (var (baseUrl, suite) in Repositories)
        {
            Report.Message($"Reading the package list of {baseUrl} {suite}...");
            var text = await DownloadIndexAsync(http, baseUrl, suite, cancel);
            index.Add(baseUrl, text);
        }

        var needed = index.Resolve(Roots, installed);
        var total = needed.Sum(p => p.Size);
        Report.Message($"{needed.Count} packages ({total / 1e6:0} MB) to bundle for an offline install.");

        var debCache = Path.Combine(cacheFolder, "debs");
        Directory.CreateDirectory(debCache);
        Directory.CreateDirectory(targetFolder);
        long done = 0;
        foreach (var package in needed)
        {
            var fileName = Path.GetFileName(package.Filename);
            var cached = Path.Combine(debCache, fileName);
            if (!File.Exists(cached) || await OsImage.Sha256OfFileAsync(cached, cancel) != package.Sha256)
            {
                var bytes = await http.GetByteArrayAsync(package.Url, cancel);
                var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (actual != package.Sha256)
                {
                    throw new InvalidDataException($"{fileName} is damaged (SHA-256 does not match the package list).");
                }

                await File.WriteAllBytesAsync(cached, bytes, cancel);
            }

            File.Copy(cached, Path.Combine(targetFolder, fileName), overwrite: true);
            done += package.Size;
            Report.Progress("Packages", done, total);
        }

        Report.ProgressDone();
        return total;
    }

    /// <summary>
    /// Fetches dists/SUITE/main/binary-arm64/Packages. Debian offers it compressed with xz; some
    /// repositories only offer gzip or plain text, so try those in turn.
    /// </summary>
    private static async Task<string> DownloadIndexAsync(HttpClient http, string baseUrl, string suite, CancellationToken cancel)
    {
        var url = $"{baseUrl}/dists/{suite}/{Component}/binary-{Architecture}/Packages";
        foreach (var extension in new[] { ".xz", ".gz", "" })
        {
            using var response = await http.GetAsync(url + extension, cancel);
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            var data = await response.Content.ReadAsStreamAsync(cancel);
            Stream plain = extension switch
            {
                ".xz" => new SharpCompress.Compressors.Xz.XZStream(data),
                ".gz" => new GZipStream(data, CompressionMode.Decompress),
                _ => data,
            };
            using var reader = new StreamReader(plain);
            return await reader.ReadToEndAsync(cancel);
        }

        throw new HttpRequestException($"No package list found at {url}(.xz/.gz)");
    }
}

/// <summary>The merged package lists of several repositories, and the dependency resolver.</summary>
public sealed class PackageIndex
{
    /// <summary>Every version of every package, by name.</summary>
    private readonly Dictionary<string, List<DebPackage>> byName = new(StringComparer.Ordinal);

    /// <summary>Packages that "Provide" a virtual name (for example several packages provide "libgl1").</summary>
    private readonly Dictionary<string, List<DebPackage>> providers = new(StringComparer.Ordinal);

    /// <summary>Adds one repository's Packages file: paragraphs of "Field: value" lines separated by blank lines.</summary>
    public void Add(string repository, string packagesText)
    {
        // Repository indexes use "\n", but accept "\r\n" too (a file saved or checked out on Windows).
        packagesText = packagesText.Replace("\r\n", "\n");
        foreach (var paragraph in packagesText.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = ParseParagraph(paragraph);
            if (!fields.TryGetValue("Package", out var name) || !fields.TryGetValue("Filename", out var filename))
            {
                continue;
            }

            var package = new DebPackage(
                name,
                fields.GetValueOrDefault("Version", "0"),
                repository,
                filename,
                long.Parse(fields.GetValueOrDefault("Size", "0")),
                fields.GetValueOrDefault("SHA256", "").ToLowerInvariant(),
                fields.GetValueOrDefault("Priority", "optional"),
                fields.GetValueOrDefault("Essential", "no") == "yes",
                fields.GetValueOrDefault("Depends", ""),
                fields.GetValueOrDefault("Pre-Depends", ""),
                fields.GetValueOrDefault("Provides", ""),
                SourceName(fields.GetValueOrDefault("Source", ""), name));

            Bucket(byName, name).Add(package);
            foreach (var provided in SplitList(package.Provides))
            {
                Bucket(providers, ParseAtom(provided).Name).Add(package);
            }
        }
    }

    /// <summary>
    /// Every package needed to install <paramref name="roots"/> on an image, following Depends and Pre-Depends
    /// (not Recommends: the install uses --no-install-recommends). For each dependency the newest version that
    /// satisfies it is chosen; for "a | b" the first alternative that exists is used, as apt does.
    /// </summary>
    /// <param name="roots">The packages to install.</param>
    /// <param name="installed">
    /// What the image already has (name -> version, from its package list). A dependency the installed version
    /// satisfies needs nothing; anything else is bundled, including newer versions of installed packages and
    /// their same-source siblings. When null the image's contents are guessed instead: every
    /// <see cref="DebPackage.InBaseSystem"/> package is assumed present and new enough, which can be wrong.
    /// </param>
    public List<DebPackage> Resolve(IEnumerable<string> roots, IReadOnlyDictionary<string, string>? installed = null)
    {
        var chosen = new Dictionary<string, DebPackage>(StringComparer.Ordinal);
        var queue = new Queue<DebPackage>();

        // Source package name -> the installed binary packages built from it. Built on first use, because it
        // is only needed when an installed package has to be upgraded.
        Dictionary<string, List<string>>? installedBySource = null;

        foreach (var root in roots)
        {
            var package = Newest(root, null, null)
                ?? throw new InvalidOperationException($"Package '{root}' is in none of the repositories.");
            Choose(package);
        }

        while (queue.Count > 0)
        {
            var package = queue.Dequeue();
            foreach (var group in SplitList(package.PreDepends).Concat(SplitList(package.Depends)))
            {
                var satisfied = false;
                foreach (var alternative in group.Split('|', StringSplitOptions.TrimEntries))
                {
                    var atom = ParseAtom(alternative);

                    // Already chosen, or provided by something already chosen: nothing more to do.
                    if (chosen.TryGetValue(atom.Name, out var existing) && Matches(existing, atom))
                    {
                        satisfied = true;
                        break;
                    }

                    // Already on the image at a good enough version: apt leaves it alone, so bundle nothing.
                    // Only an exact name match counts; a virtual name provided by an installed package is
                    // resolved from the repositories like any other, which at worst bundles one spare package.
                    if (installed is not null &&
                        installed.TryGetValue(atom.Name, out var installedVersion) &&
                        (atom.Op is null || DebVersion.Satisfies(installedVersion, atom.Op, atom.Version!)))
                    {
                        satisfied = true;
                        break;
                    }

                    var candidate = Newest(atom.Name, atom.Op, atom.Version) ?? Provider(atom, chosen);
                    if (candidate is not null)
                    {
                        Choose(candidate);
                        satisfied = true;
                        break;
                    }
                }

                if (!satisfied)
                {
                    throw new InvalidOperationException($"Cannot satisfy '{group}' needed by {package.Name}.");
                }
            }
        }

        return chosen.Values
            .Where(p => installed is null ? !p.InBaseSystem : !IsInstalledExactly(p))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToList();

        // Picks a package and, when it upgrades one the image has, its installed same-source siblings too.
        void Choose(DebPackage package)
        {
            if (!Enqueue(package))
            {
                return;
            }

            if (installed is null || !installed.TryGetValue(package.Name, out var current) ||
                DebVersion.Compare(package.Version, current) <= 0)
            {
                return;
            }

            // Binaries built from one source usually depend on each other with exact versions (libsystemd0 and
            // systemd, libc6 and libc-bin, libssl3t64 and openssl), so upgrading one means apt must upgrade the
            // installed others as well, and their .debs have to be on the card too.
            installedBySource ??= GroupInstalledBySource(installed);
            if (!installedBySource.TryGetValue(package.Source, out var siblings))
            {
                return;
            }

            foreach (var sibling in siblings)
            {
                var newest = Newest(sibling, null, null);
                if (newest is not null && DebVersion.Compare(newest.Version, installed[sibling]) > 0)
                {
                    Choose(newest);
                }
            }
        }

        bool Enqueue(DebPackage package)
        {
            if (chosen.TryAdd(package.Name, package))
            {
                queue.Enqueue(package);
                return true;
            }

            return false;
        }

        bool IsInstalledExactly(DebPackage package)
        {
            return installed!.TryGetValue(package.Name, out var version) && DebVersion.Compare(version, package.Version) == 0;
        }
    }

    /// <summary>
    /// Groups the installed packages by the source package the repositories say they are built from. The newest
    /// repository version's Source is used; an installed package no repository knows is left out.
    /// </summary>
    private Dictionary<string, List<string>> GroupInstalledBySource(IReadOnlyDictionary<string, string> installed)
    {
        var bySource = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var name in installed.Keys.Order(StringComparer.Ordinal))
        {
            var newest = Newest(name, null, null);
            if (newest is not null)
            {
                Bucket(bySource, newest.Source).Add(name);
            }
        }

        return bySource;
    }

    /// <summary>
    /// The source package name from a "Source:" field, which may carry a version ("glibc (2.41-12)") when the
    /// binary's version differs from the source's. A missing field means the source has the binary's own name.
    /// </summary>
    private static string SourceName(string field, string packageName)
    {
        var paren = field.IndexOf('(');
        var name = (paren >= 0 ? field[..paren] : field).Trim();
        return name.Length == 0 ? packageName : name;
    }

    private DebPackage? Newest(string name, string? op, string? version)
    {
        if (!byName.TryGetValue(name, out var versions))
        {
            return null;
        }

        return versions
            .Where(p => op is null || DebVersion.Satisfies(p.Version, op, version!))
            .OrderByDescending(p => p.Version, Comparer<string>.Create(DebVersion.Compare))
            .FirstOrDefault();
    }

    /// <summary>A real package that provides a virtual one. Versioned virtual dependencies are rare and skipped.</summary>
    private DebPackage? Provider(Atom atom, Dictionary<string, DebPackage> chosen)
    {
        if (atom.Op is not null || !providers.TryGetValue(atom.Name, out var list))
        {
            return null;
        }

        // Prefer a provider that is already being installed, so two packages that each provide the same
        // thing (and usually conflict with each other) are never both picked.
        var already = list.FirstOrDefault(p => chosen.TryGetValue(p.Name, out var c) && c == p);
        if (already is not null)
        {
            return already;
        }

        return list.OrderByDescending(p => p.Version, Comparer<string>.Create(DebVersion.Compare)).First();
    }

    private static bool Matches(DebPackage package, Atom atom)
    {
        return atom.Op is null || DebVersion.Satisfies(package.Version, atom.Op, atom.Version!);
    }

    private sealed record Atom(string Name, string? Op, string? Version);

    /// <summary>
    /// Parses "libfoo1:any (>= 1.2) [arm64]" into name, operator and version. The ":any" architecture
    /// qualifier and "[...]" architecture lists do not matter for a single-architecture install.
    /// </summary>
    private static Atom ParseAtom(string text)
    {
        text = text.Trim();
        var bracket = text.IndexOf('[');
        if (bracket >= 0)
        {
            text = text[..bracket].Trim();
        }

        string? op = null;
        string? version = null;
        var paren = text.IndexOf('(');
        if (paren >= 0)
        {
            var inside = text[(paren + 1)..text.IndexOf(')', paren)].Trim();
            var operatorLength = inside.TakeWhile(c => c is '<' or '>' or '=').Count();
            op = inside[..operatorLength];
            version = inside[operatorLength..].Trim();
            text = text[..paren].Trim();
        }

        var colon = text.IndexOf(':');
        if (colon >= 0)
        {
            text = text[..colon];
        }

        return new Atom(text, op, version);
    }

    private static IEnumerable<string> SplitList(string value)
    {
        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Lines starting with a space continue the previous field (used by long Description fields).</summary>
    private static Dictionary<string, string> ParseParagraph(string paragraph)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        string? last = null;
        foreach (var line in paragraph.Split('\n'))
        {
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] is ' ' or '\t')
            {
                if (last is not null)
                {
                    fields[last] += "\n" + line.Trim();
                }

                continue;
            }

            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                last = line[..colon];
                fields[last] = line[(colon + 1)..].Trim();
            }
        }

        return fields;
    }

    private static List<T> Bucket<T>(Dictionary<string, List<T>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }
}
