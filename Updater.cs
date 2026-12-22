using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace TuneHalo;

/// <summary>A newer release, with its installer and checksum files.</summary>
public sealed record UpdateInfo(Version Version, string FileName, Uri Installer, Uri Checksum);

/// <summary>
/// Updates the app from the "latest release" of a GitHub or Gitea repository (same JSON on both).
/// The release needs {App}-Setup-{version}.exe and its .sha256; until both are attached it is ignored.
/// </summary>
public sealed class Updater
{
    private readonly string _app;
    private readonly Uri _latestUrl;
    private readonly Func<string?> _token;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(15) };

    public Updater(string app, string latestReleaseUrl, Func<string?>? token = null)
    {
        _app = app;
        _latestUrl = new Uri(latestReleaseUrl);
        _token = token ?? (() => null);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(app);
    }

    public static Version Current => Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0));

    /// <summary>False for a dev build: only a copy laid down by the installer (its uninstaller sits next to it) updates itself.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "unins000.exe"));

    /// <summary>Returns the newer release, or null when up to date.</summary>
    public async Task<UpdateInfo?> CheckAsync(Version current)
    {
        using var resp = await SendAsync(_latestUrl);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Releases inaccessibles : dépôt privé (jeton requis), jeton refusé ou aucune release publiée.");
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

        string tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        string number = tag.TrimStart('v', 'V');
        if (!Version.TryParse(number, out var parsed)) return null;
        var version = Normalize(parsed);
        if (version <= Normalize(current)) return null;

        string file = $"{_app}-Setup-{number}.exe";
        var assets = doc.RootElement.GetProperty("assets").EnumerateArray()
            .ToDictionary(a => a.GetProperty("name").GetString() ?? "", a => a.GetProperty("browser_download_url").GetString() ?? "");
        // The CI attaches the files a few minutes after the release is published.
        if (!assets.TryGetValue(file, out var exe) || !assets.TryGetValue(file + ".sha256", out var sha)) return null;
        return new UpdateInfo(version, file, new Uri(exe), new Uri(sha));
    }

    /// <summary>Downloads the installer and checks its SHA-256. Returns its path.</summary>
    public async Task<string> DownloadAsync(UpdateInfo u)
    {
        string expected;
        using (var resp = await SendAsync(u.Checksum))
        {
            resp.EnsureSuccessStatusCode();
            expected = (await resp.Content.ReadAsStringAsync()).Trim().Split(' ', '\t', '\r', '\n')[0];
        }

        string dir = Path.Combine(Path.GetTempPath(), _app + "-Update");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, u.FileName);
        if (File.Exists(path) && Same(await HashAsync(path), expected)) return path;
        foreach (var old in Directory.GetFiles(dir)) File.Delete(old);

        using (var resp = await SendAsync(u.Installer))
        {
            resp.EnsureSuccessStatusCode();
            await using var target = File.Create(path);
            await resp.Content.CopyToAsync(target);
        }
        if (!Same(await HashAsync(path), expected))
        {
            File.Delete(path);
            throw new InvalidDataException("Mise à jour refusée : le SHA-256 de l'installeur ne correspond pas à celui de la release.");
        }
        return path;
    }

    /// <summary>Starts the silent installer, which replaces the exe and relaunches it. The caller must quit right after.</summary>
    public static void Install(string installer, bool autoStart) =>
        Process.Start(new ProcessStartInfo(installer)
        {
            UseShellExecute = false,
            // Without /MERGETASKS the installer would restore the auto-start choice of the previous install.
            Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MERGETASKS=\"{(autoStart ? "" : "!")}autostart\"",
        });

    private Task<HttpResponseMessage> SendAsync(Uri url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        // Never hand the token to another host.
        if (_token() is { Length: > 0 } t && url.Scheme == Uri.UriSchemeHttps && url.Authority == _latestUrl.Authority)
            req.Headers.Authorization = new AuthenticationHeaderValue("token", t);
        return _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
}
