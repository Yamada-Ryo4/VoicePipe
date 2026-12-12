using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace VoicePipe.Services;

/// <summary>检查更新结果。</summary>
public record UpdateCheckResult(
    bool Available,
    string LocalVersion,
    string LatestVersion,
    string? DownloadUrl,
    string? HtmlUrl,
    string? Error,
    string? ExpectedSha256 = null);

/// <summary>Checks GitHub releases and downloads installers only when GitHub API metadata supplies a SHA-256 digest.</summary>
public sealed class UpdateService
{
    private const string Owner = "Yamada-Ryo4";
    private const string Repo = "VoicePipe";
    private const string LatestApi = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
    private const string SetupAssetName = "VoicePipeSetup.exe";
    private const long MaximumInstallerBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);
    private static readonly object LaunchLock = new();

    private sealed class RefCountedHttpClient
    {
        public readonly HttpClient Client;
        private int _refCount = 1; // 1 for the active slot held by UpdateService

        public RefCountedHttpClient(HttpClient client) => Client = client;

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                Client.Dispose();
        }
    }

    private readonly object _proxyLock = new();
    private RefCountedHttpClient _downloadClient = new(CreateClient(DownloadTimeout, null));
    private string _proxyMode = "none";
    private string _proxyAddress = "";

    public string? LastDownloadError { get; private set; }

    private static HttpClient CreateClient(TimeSpan timeout, WebProxy? proxy, bool bypassSystemProxy = false)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = !bypassSystemProxy };
        if (proxy != null)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VoicePipe-UpdateChecker");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static bool TryCreateWebProxy(string rawAddress, string defaultScheme, string[] allowedSchemes, out WebProxy? proxy)
    {
        proxy = null;
        string url = rawAddress.Trim();
        if (string.IsNullOrEmpty(url)) return true;

        bool hasAllowedScheme = false;
        foreach (string scheme in allowedSchemes)
        {
            if (url.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase))
            {
                hasAllowedScheme = true;
                break;
            }
        }
        if (!hasAllowedScheme)
            url = defaultScheme + "://" + url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return false;

        bool schemeOk = false;
        foreach (string scheme in allowedSchemes)
        {
            if (uri.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase))
            {
                schemeOk = true;
                break;
            }
        }
        if (!schemeOk) return false;

        try
        {
            proxy = new WebProxy(uri);
            return true;
        }
        catch (UriFormatException)
        {
            proxy = null;
            return false;
        }
    }

    public void ApplyProxySettings(string mode, string address)
    {
        string normalizedMode = string.IsNullOrWhiteSpace(mode) ? "none" : mode.Trim().ToLowerInvariant();
        string normalizedAddress = address?.Trim() ?? "";
        WebProxy? proxy = null;

        if (normalizedMode == "http" && !string.IsNullOrEmpty(normalizedAddress))
        {
            if (!TryCreateWebProxy(normalizedAddress, "http", new[] { "http", "https" }, out proxy))
            {
                Serilog.Log.Warning("UpdateService: invalid HTTP proxy address '{Address}'; falling back to direct connection", normalizedAddress);
                proxy = null;
            }
        }
        else if (normalizedMode == "socks5" && !string.IsNullOrEmpty(normalizedAddress))
        {
            if (!TryCreateWebProxy(normalizedAddress, "socks5", new[] { "socks5", "socks" }, out proxy))
            {
                Serilog.Log.Warning("UpdateService: invalid SOCKS5 proxy address '{Address}'; falling back to direct connection", normalizedAddress);
                proxy = null;
            }
        }
        else if (normalizedMode == "urlprefix" && !string.IsNullOrEmpty(normalizedAddress))
        {
            if (!Uri.TryCreate(normalizedAddress.TrimEnd('/') + "/", UriKind.Absolute, out var parsed) ||
                parsed.Scheme != Uri.UriSchemeHttps)
            {
                Serilog.Log.Warning("UpdateService: invalid HTTPS URL prefix proxy '{Address}'; falling back to direct connection", normalizedAddress);
            }
        }

        var replacement = new RefCountedHttpClient(CreateClient(DownloadTimeout, proxy));
        RefCountedHttpClient previous;
        lock (_proxyLock)
        {
            _proxyMode = normalizedMode;
            _proxyAddress = normalizedAddress;
            previous = _downloadClient;
            _downloadClient = replacement;
        }
        previous.Release();
    }

    private RefCountedHttpClient AcquireDownloadClient()
    {
        lock (_proxyLock)
        {
            var current = _downloadClient;
            current.AddRef();
            return current;
        }
    }

    private bool TryGetUrlPrefix(out Uri prefix)
    {
        prefix = null!;
        string mode;
        string address;
        lock (_proxyLock)
        {
            mode = _proxyMode;
            address = _proxyAddress;
        }
        if (mode != "urlprefix") return false;
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttps) return false;
        prefix = parsed;
        return true;
    }

    internal static bool IsGithubHost(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    internal bool TryPrepareDownloadUri(string url, out Uri actualUrl)
    {
        actualUrl = null!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var githubUrl) || !IsGithubHost(githubUrl)) return false;
        if (!TryGetUrlPrefix(out var prefix))
        {
            actualUrl = githubUrl;
            return true;
        }

        // A URL-prefix proxy is an explicitly configured route, but it must itself be HTTPS.
        if (!Uri.TryCreate(prefix.AbsoluteUri + githubUrl.AbsoluteUri.TrimStart('/'), UriKind.Absolute, out var proxied)) return false;
        actualUrl = proxied;
        return true;
    }

    internal static bool IsAllowedInstallerSize(long? contentLength) =>
        contentLength is null || (contentLength > 0 && contentLength <= MaximumInstallerBytes);

    public static string LocalVersion
    {
        get
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? "0.0.0" : FormatAssemblyVersion(version);
        }
    }

    public static string FormatAssemblyVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Revision > 0 ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    public async Task<UpdateCheckResult> CheckAsync()
    {
        string local = LocalVersion;
        try
        {
            // Verification metadata bypasses both VoicePipe-configured and system proxies;
            // it is therefore an independent api.github.com verifier for proxy-delivered assets.
            using var metadataClient = CreateClient(MetadataTimeout, null, bypassSystemProxy: true);
            using var timeout = new CancellationTokenSource(MetadataTimeout);
            using var response = await metadataClient.GetAsync(LatestApi, timeout.Token);
            response.EnsureSuccessStatusCode();
            string metadata = await ReadBoundedStringAsync(response.Content, 2 * 1024 * 1024, timeout.Token);
            using var doc = JsonDocument.Parse(metadata);
            var root = doc.RootElement;
            string latest = NormalizeVersion(root.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? "" : "");
            string htmlUrl = root.TryGetProperty("html_url", out var html) ? html.GetString() ?? "" : "";
            string? downloadUrl = null;
            string? digest = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (!asset.TryGetProperty("name", out var name) || !string.Equals(name.GetString(), SetupAssetName, StringComparison.OrdinalIgnoreCase)) continue;
                    downloadUrl = asset.TryGetProperty("browser_download_url", out var url) ? url.GetString() : null;
                    string rawDigest = asset.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
                    digest = NormalizeSha256(rawDigest);
                    break;
                }
            }

            bool available = CompareVersions(latest, local) > 0;
            string? error = available && (downloadUrl == null || digest == null)
                ? "The GitHub release does not provide a verifiable SHA-256 installer digest."
                : null;
            return new UpdateCheckResult(available && error == null, local, latest, downloadUrl, htmlUrl, error, digest);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "UpdateService: 检查更新失败");
            return new UpdateCheckResult(false, local, local, null, null, ex.Message);
        }
    }

    internal static bool CanDownloadVerified(UpdateCheckResult result) =>
        !string.IsNullOrWhiteSpace(result.DownloadUrl) && TryCanonicalSha256(result.ExpectedSha256, out _);

    public async Task<string?> DownloadInstallerAsync(string downloadUrl, string? expectedSha256, IProgress<double>? progress = null)
    {
        LastDownloadError = null;
        if (!TryCanonicalSha256(expectedSha256, out string expected))
            return FailDownload("No verifiable SHA-256 digest was supplied by GitHub.");
        if (!TryPrepareDownloadUri(downloadUrl, out var current))
            return FailDownload("The installer URL is not an allowed HTTPS GitHub route.");

        string directory = Path.Combine(Path.GetTempPath(), "VoicePipe", "updates", Guid.NewGuid().ToString("N"));
        string staging = Path.Combine(directory, SetupAssetName + ".download");
        string destination = Path.Combine(directory, SetupAssetName);
        bool verified = false;
        var downloadClient = AcquireDownloadClient();
        try
        {
            using var timeout = new CancellationTokenSource(DownloadTimeout);
            Directory.CreateDirectory(directory);
            using var response = await GetFollowingAllowedRedirectsAsync(downloadClient.Client, current, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (!IsAllowedInstallerSize(response.Content.Headers.ContentLength))
                return FailDownload("Installer size is invalid or exceeds the download limit.");

            string actual;
            {
                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
                await using var destinationStream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token)) > 0)
                {
                    total += read;
                    if (total > MaximumInstallerBytes) return FailDownload("Installer exceeds the download limit.");
                    hash.AppendData(buffer, 0, read);
                    await destinationStream.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                    if (response.Content.Headers.ContentLength is long known && known > 0) progress?.Report(Math.Min(1, (double)total / known));
                }
                await destinationStream.FlushAsync(timeout.Token);
                actual = Convert.ToHexString(hash.GetHashAndReset());
            }
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)))
                return FailDownload("Installer SHA-256 does not match the digest published by GitHub.");

            // The verified artifact is promoted only within the freshly-created private update
            // directory. File.Move cannot overwrite an existing unrelated file.
            File.Move(staging, destination);
            verified = true;
            progress?.Report(1);
            Serilog.Log.Information("UpdateService: verified installer downloaded to {Path}", destination);
            return destination;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "UpdateService: verified installer download failed");
            return FailDownload("Installer download or verification failed.");
        }
        finally
        {
            downloadClient.Release();
            if (!verified)
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
                catch (Exception ex) { Serilog.Log.Warning(ex, "UpdateService: failed to remove incomplete update directory {Path}", directory); }
            }
        }
    }

    private static async Task<HttpResponseMessage> GetFollowingAllowedRedirectsAsync(HttpClient client, Uri initial, CancellationToken cancellationToken)
    {
        Uri current = initial;
        for (int redirects = 0; redirects < 4; redirects++)
        {
            var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            int statusCode = (int)response.StatusCode;
            if (statusCode < 300 || statusCode >= 400) return response;
            Uri? target = response.Headers.Location;
            if (target != null && !target.IsAbsoluteUri) target = new Uri(current, target);
            response.Dispose();
            if (target == null || !IsGithubHost(target)) throw new HttpRequestException("Update redirect left an allowed HTTPS GitHub route.");
            current = target;
        }
        throw new HttpRequestException("Too many installer redirects.");
    }

    /// <summary>Launches only an artifact re-hashed from a non-writable open handle.</summary>
    public bool TryLaunchVerifiedInstaller(string installerPath, string? expectedSha256)
    {
        if (!TryCanonicalSha256(expectedSha256, out string expected))
        {
            LastDownloadError = "Installer verification metadata is invalid.";
            return false;
        }

        lock (LaunchLock)
        {
            try
            {
                using var artifact = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                string actual = Convert.ToHexString(SHA256.HashData(artifact));
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)))
                {
                    LastDownloadError = "Installer changed after download verification.";
                    Serilog.Log.Warning("UpdateService: refusing installer whose launch-time digest does not match GitHub metadata");
                    return false;
                }

                var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = installerPath,
                    UseShellExecute = true
                });
                if (process == null)
                {
                    LastDownloadError = "Could not start the verified installer.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "UpdateService: verified installer launch failed");
                LastDownloadError = "Could not start the verified installer.";
                return false;
            }
        }
    }

    private string? FailDownload(string message)
    {
        LastDownloadError = message;
        Serilog.Log.Warning("UpdateService: {Message}", message);
        return null;
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken)) > 0)
        {
            if (buffer.Length + read > maximumBytes) throw new InvalidDataException("Update metadata exceeds the allowed size.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    /// <summary>Converts GitHub's <c>sha256:</c> digest to the canonical 64-character uppercase hex form.</summary>
    internal static string? NormalizeSha256(string digest)
    {
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string hex = digest.Substring(prefix.Length);
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToUpperInvariant() : null;
    }

    /// <summary>Accepts the stored canonical digest or GitHub's raw <c>sha256:</c> representation.</summary>
    internal static bool TryCanonicalSha256(string? digest, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(digest)) return false;
        string candidate = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? digest.Substring("sha256:".Length)
            : digest;
        if (candidate.Length != 64 || !candidate.All(Uri.IsHexDigit)) return false;
        canonical = candidate.ToUpperInvariant();
        return true;
    }

    private static string NormalizeVersion(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "0.0.0";
        string s = tag.Trim();
        int i = 0;
        while (i < s.Length && !char.IsDigit(s[i])) i++;
        s = s.Substring(i);
        int j = 0;
        while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '.')) j++;
        s = s.Substring(0, j);
        return string.IsNullOrEmpty(s) ? "0.0.0" : s;
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        int len = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < len; i++)
        {
            int na = i < pa.Length && int.TryParse(pa[i], out var x) ? x : 0;
            int nb = i < pb.Length && int.TryParse(pb[i], out var y) ? y : 0;
            if (na != nb) return na - nb;
        }
        return 0;
    }
}
